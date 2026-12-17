using System.Text.Json;
using Eolent.FiscalCz.Outbox;
using Xunit;

namespace Eolent.FiscalCz.Tests;

/// <summary>Runs the hub's retry-scenarios.json on a fake clock against <see cref="SaleOutbox"/>. Time is whole seconds from the moment the sale is stored. The loop is the test's; every decision is the outbox's and the classifier's.</summary>
public class OutboxScenarioTests
{
    private static readonly DateTimeOffset Zero = new(2027, 1, 5, 9, 0, 0, TimeSpan.Zero);

    public static TheoryData<string> ScenarioIds()
    {
        using var doc = HubFiles.Json("vectors", "retry-scenarios.json");
        var data = new TheoryData<string>();
        foreach (var s in doc.RootElement.GetProperty("scenarios").EnumerateArray())
        {
            data.Add(s.GetProperty("id").GetString()!);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(ScenarioIds))]
    public void The_scenario_conforms(string id)
    {
        using var doc = HubFiles.Json("vectors", "retry-scenarios.json");
        var scenario = doc.RootElement.GetProperty("scenarios").EnumerateArray().Single(s => s.GetProperty("id").GetString() == id);
        var run = new Run(scenario);
        run.Execute();
        var problems = run.Compare(scenario.GetProperty("expect"));
        Assert.True(problems.Count == 0, string.Join("\n", problems));
    }

    private sealed record Attempt(int At, string Sale, string Uuid, bool PrvniZaslani, string Outcome, int? AfterPrevious);

    private sealed record Observed(int At, string Type, string Sale, int? Hours, bool? Late, int? Code, bool WrongAddress);

    private sealed class Pending
    {
        public required string Outcome { get; init; }

        public required int EndsAt { get; init; }

        public bool Crashed { get; set; }
    }

    private sealed class Run
    {
        private readonly JsonElement _scenario;
        private readonly Dictionary<string, SaleRecord> _sales = [];
        private readonly Dictionary<string, Queue<string>> _scripts = [];
        private readonly Dictionary<string, Pending> _pending = [];
        private readonly Dictionary<string, int> _lastAttemptEnd = [];
        private readonly List<Attempt> _attempts = [];
        private readonly List<Observed> _events = [];
        private readonly List<(int At, string Sale, SaleState State)> _states = [];
        private readonly Dictionary<string, JsonElement> _answers = [];
        private readonly Dictionary<string, string> _envelopes = [];
        private readonly double _jitter;
        private readonly int _claimTtl;
        private readonly int _timeout;
        private readonly int _drain;
        private readonly EetEnvironment _environment;

        public Run(JsonElement scenario)
        {
            _scenario = scenario;
            var cfg = scenario.TryGetProperty("config", out var c) ? c : default;
            int Int(string name, int fallback) => cfg.ValueKind == JsonValueKind.Object && cfg.TryGetProperty(name, out var v) ? v.GetInt32() : fallback;
            _claimTtl = Int("claimTtlSeconds", 300);
            _timeout = Int("timeoutSeconds", 5);
            _drain = Int("drainPerSecond", int.MaxValue);
            var j = cfg.ValueKind == JsonValueKind.Object && cfg.TryGetProperty("jitter", out var jv) ? jv.GetString() : "none";
            _jitter = j switch { "min" => 1 - SaleOutbox.JitterBand, "max" => 1 + SaleOutbox.JitterBand, _ => 1.0 };
            var env = cfg.ValueKind == JsonValueKind.Object && cfg.TryGetProperty("environment", out var e) ? e.GetString() : "production";
            _environment = env == "playground" ? EetEnvironment.Playground : EetEnvironment.Production;
            using var all = AnswerFixtures.Answers();
            foreach (var a in all.RootElement.GetProperty("answers").EnumerateArray())
            {
                _answers[a.GetProperty("id").GetString()!] = a.Clone();
            }
        }

        private static DateTimeOffset At(int seconds) => Zero.AddSeconds(seconds);

        private void Add(JsonElement spec, int t)
        {
            var id = spec.GetProperty("id").GetString()!;
            var before = spec.TryGetProperty("soldSecondsBeforeStored", out var b) ? b.GetInt32() : 0;
            _sales[id] = SaleRecord.Stored(id, At(t - before), At(t));
            _scripts[id] = new Queue<string>(spec.TryGetProperty("authority", out var a) ? a.EnumerateArray().Select(x => x.GetString()!) : []);
            _states.Add((t, id, SaleState.Pending));
        }

        private void Set(string id, SaleRecord record, int t)
        {
            if (_sales[id].State != record.State)
            {
                _states.Add((t, id, record.State));
            }

            _sales[id] = record;
        }

        private void Publish(IEnumerable<SaleEvent> raised, int t) =>
            _events.AddRange(raised.Select(e => new Observed(t, e.Type, e.SaleId, e.OverdueHours, e.Late, e.ErrorCode, e.WrongAddress)));

        private AnswerOutcome Outcome(string id)
        {
            var entry = _answers[id];
            if (!entry.TryGetProperty("answer", out _))
            {
                return new AnswerOutcome(AnswerOutcomeKind.Transient, null, false, false, null, []); // an HTTP error, a _timeout, no answer: nothing to parse
            }

            if (!_envelopes.TryGetValue(id, out var envelope))
            {
                _envelopes[id] = envelope = AnswerFixtures.Envelope(entry);
            }

            return AnswerClassifier.Operational(envelope, AnswerFixtures.RequestUuid, _environment, AnswerFixtures.Trust(), AnswerFixtures.Now);
        }

        private void Result(string id, string outcomeId, int t)
        {
            _pending.Remove(id);
            var (record, raised) = SaleOutbox.Complete(_sales[id], Outcome(outcomeId), At(t), _jitter);
            Set(id, record, t);
            Publish(raised, t);
        }

        public void Execute()
        {
            if (_scenario.TryGetProperty("sales", out var initial))
            {
                foreach (var s in initial.EnumerateArray())
                {
                    Add(s, 0);
                }
            }

            if (_scenario.TryGetProperty("salesGenerated", out var g))
            {
                var authority = g.GetProperty("authority").EnumerateArray().Select(x => x.GetString()!).ToArray();
                for (var i = 1; i <= g.GetProperty("count").GetInt32(); i++)
                {
                    var id = $"{g.GetProperty("prefix").GetString()}{i}";
                    _sales[id] = SaleRecord.Stored(id, At(0), At(0));
                    _scripts[id] = new Queue<string>(authority);
                    _states.Add((0, id, SaleState.Pending));
                }
            }

            var timeline = _scenario.TryGetProperty("events", out var ev) ? ev.EnumerateArray().ToList() : [];
            var until = _scenario.GetProperty("untilSeconds").GetInt32();
            var uuids = 0;
            for (var t = 0; t <= until; t++)
            {
                foreach (var e in timeline.Where(e => e.GetProperty("at").GetInt32() == t))
                {
                    var what = e.GetProperty("do").GetString();
                    if (what == "addSales")
                    {
                        foreach (var spec in e.GetProperty("sales").EnumerateArray())
                        {
                            Add(spec, t);
                        }

                        continue;
                    }

                    var id = e.GetProperty("sale").GetString()!;
                    if (what == "crash" && _pending.TryGetValue(id, out var p))
                    {
                        p.Crashed = true;
                    }
                    else if (what == "resend")
                    {
                        Set(id, SaleOutbox.Resend(_sales[id], At(t)), t);
                    }
                }

                foreach (var (id, p) in _pending.Where(x => !x.Value.Crashed && x.Value.EndsAt <= t).ToList())
                {
                    Result(id, p.Outcome, t);
                }

                foreach (var id in _sales.Keys.ToList())
                {
                    Set(id, SaleOutbox.ExpireClaim(_sales[id], At(t)), t);
                    if (_sales[id].State != SaleState.Sending)
                    {
                        _pending.Remove(id);
                    }
                }

                foreach (var id in _sales.Keys.ToList())
                {
                    var (record, raised) = SaleOutbox.CheckOverdue(_sales[id], At(t));
                    Set(id, record, t);
                    Publish(raised, t);
                }

                var budget = _drain;
                foreach (var id in _sales.Keys.ToList())
                {
                    if (budget <= 0)
                    {
                        break;
                    }

                    if (!SaleOutbox.IsDue(_sales[id], At(t)))
                    {
                        continue;
                    }

                    budget--;
                    var outcome = _scripts[id].Count > 0 ? _scripts[id].Dequeue() : "no-answer";
                    var slow = outcome is "timeout" or "no-answer";
                    var uuid = $"uuid-{++uuids}";
                    var (claimed, plan) = SaleOutbox.Claim(_sales[id], At(t), TimeSpan.FromSeconds(_claimTtl), uuid);
                    _attempts.Add(new Attempt(t, id, plan.UuidZpravy, plan.PrvniZaslani, outcome, _lastAttemptEnd.TryGetValue(id, out var le) ? t - le : null));
                    var end = slow ? t + _timeout : t;
                    _lastAttemptEnd[id] = end;
                    Set(id, claimed, t);
                    _pending[id] = new Pending { Outcome = outcome == "crash" ? "no-answer" : outcome, EndsAt = end, Crashed = outcome == "crash" };
                    if (!slow && outcome != "crash")
                    {
                        Result(id, outcome, t);
                    }
                }
            }
        }

        public List<string> Compare(JsonElement expect)
        {
            var problems = new List<string>();
            if (expect.TryGetProperty("attemptsBySale", out var bySale))
            {
                foreach (var sale in bySale.EnumerateObject())
                {
                    var got = _attempts.Where(a => a.Sale == sale.Name).ToList();
                    var want = sale.Value.EnumerateArray().ToList();
                    if (got.Count != want.Count)
                    {
                        problems.Add($"{sale.Name}: {got.Count} _attempts, expected {want.Count}");
                        continue;
                    }

                    for (var i = 0; i < want.Count; i++)
                    {
                        var w = want[i];
                        var g = got[i];
                        if (g.PrvniZaslani != w.GetProperty("prvni_zaslani").GetBoolean())
                        {
                            problems.Add($"{sale.Name} attempt {i + 1}: prvni_zaslani {g.PrvniZaslani}");
                        }

                        if (g.Outcome != w.GetProperty("outcome").GetString())
                        {
                            problems.Add($"{sale.Name} attempt {i + 1}: outcome {g.Outcome}");
                        }

                        if (w.TryGetProperty("afterPreviousResultSeconds", out var n))
                        {
                            var nominal = n.GetInt32();
                            if (g.AfterPrevious is not { } d || d < Math.Floor(nominal * (1 - SaleOutbox.JitterBand)) || d > Math.Ceiling(nominal * (1 + SaleOutbox.JitterBand)))
                            {
                                problems.Add($"{sale.Name} attempt {i + 1}: waited {g.AfterPrevious} s, expected {nominal} s within 20%");
                            }
                        }
                    }

                    if (got.Select(a => a.Uuid).Distinct().Count() != got.Count)
                    {
                        problems.Add($"{sale.Name}: a uuid_zpravy was reused");
                    }

                    if (got.Skip(1).Any(a => a.PrvniZaslani))
                    {
                        problems.Add($"{sale.Name}: prvni_zaslani true after the first attempt");
                    }
                }
            }

            if (expect.TryGetProperty("minAttempts", out var min))
            {
                foreach (var m in min.EnumerateObject().Where(m => _attempts.Count(a => a.Sale == m.Name) < m.Value.GetInt32()))
                {
                    problems.Add($"{m.Name}: fewer than {m.Value.GetInt32()} attempts");
                }
            }

            if (expect.TryGetProperty("final", out var final))
            {
                foreach (var sale in final.EnumerateObject())
                {
                    var s = _sales[sale.Name];
                    foreach (var field in sale.Value.EnumerateObject())
                    {
                        var actual = field.Name switch
                        {
                            "state" => JsonSerializer.Serialize(Camel(s.State)),
                            "pok" => JsonSerializer.Serialize(s.Pok),
                            "late" => JsonSerializer.Serialize(s.Late),
                            "playground" => JsonSerializer.Serialize(s.Playground),
                            "warnings" => JsonSerializer.Serialize(s.Warnings ?? []),
                            _ => "?",
                        };
                        if (actual != Normalize(field.Value))
                        {
                            problems.Add($"{sale.Name}: final {field.Name} is {actual}, expected {field.Value.GetRawText()}");
                        }
                    }
                }
            }

            if (expect.TryGetProperty("stateAt", out var stateAt))
            {
                foreach (var w in stateAt.EnumerateArray())
                {
                    var sale = w.GetProperty("sale").GetString()!;
                    var at = w.GetProperty("at").GetInt32();
                    var changes = _states.Where(s => s.Sale == sale && s.At <= at).ToList();
                    var state = changes.Count == 0 ? SaleState.Pending : changes[^1].State;
                    if (Camel(state) != w.GetProperty("state").GetString())
                    {
                        problems.Add($"{sale}: at {at} s the state is {Camel(state)}, expected {w.GetProperty("state").GetString()}");
                    }
                }
            }

            if (expect.TryGetProperty("events", out var wantEvents))
            {
                var got = _events.ToList();
                foreach (var w in wantEvents.EnumerateArray())
                {
                    var tol = w.TryGetProperty("toleranceSeconds", out var tv) ? tv.GetInt32() : 0;
                    var idx = got.FindIndex(g => g.Type == w.GetProperty("type").GetString() && g.Sale == w.GetProperty("sale").GetString()
                        && (!w.TryGetProperty("hours", out var h) || g.Hours == h.GetInt32())
                        && (!w.TryGetProperty("late", out var l) || g.Late == l.GetBoolean())
                        && (!w.TryGetProperty("code", out var c) || g.Code == c.GetInt32())
                        && (!w.TryGetProperty("wrongAddress", out var wa) || g.WrongAddress == wa.GetBoolean())
                        && Math.Abs(g.At - w.GetProperty("at").GetInt32()) <= tol);
                    if (idx < 0)
                    {
                        problems.Add($"missing event {w.GetRawText()}");
                    }
                    else
                    {
                        got.RemoveAt(idx);
                    }
                }

                if (expect.TryGetProperty("noOtherEvents", out var no) && no.GetBoolean())
                {
                    problems.AddRange(got.Select(g => $"unexpected event {g}"));
                }
            }

            if (expect.TryGetProperty("maxAttemptsPerSecond", out var max))
            {
                var worst = _attempts.GroupBy(a => a.At).Select(g => g.Count()).DefaultIfEmpty(0).Max();
                if (worst > max.GetInt32())
                {
                    problems.Add($"{worst} _attempts in one second, at most {max.GetInt32()}");
                }
            }

            return problems;
        }

        private static string Camel(SaleState s) => char.ToLowerInvariant(s.ToString()[0]) + s.ToString()[1..];

        private static string Normalize(JsonElement e) => JsonSerializer.Serialize(JsonSerializer.Deserialize<object>(e.GetRawText()), new JsonSerializerOptions());
    }
}
