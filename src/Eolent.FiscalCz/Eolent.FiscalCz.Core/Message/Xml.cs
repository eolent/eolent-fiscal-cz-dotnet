using System.Globalization;
using System.Security.Cryptography;
using System.Security.Cryptography.Xml;
using System.Text;
using System.Xml;

namespace Eolent.FiscalCz.Message;

internal static class Xml
{
    public static string Time(DateTimeOffset t) => new DateTimeOffset(t.Ticks - (t.Ticks % TimeSpan.TicksPerSecond), t.Offset)
        .ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture);

    public static string Amount(decimal a) => a.ToString("0.00", CultureInfo.InvariantCulture);

    public static string Escape(string s) => s.Replace("&", "&amp;", StringComparison.Ordinal).Replace("<", "&lt;", StringComparison.Ordinal).Replace("\"", "&quot;", StringComparison.Ordinal);

    public static XmlDocument Load(string xml)
    {
        var doc = new XmlDocument { PreserveWhitespace = true, XmlResolver = null };
        using var reader = XmlReader.Create(new StringReader(xml), new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
        doc.Load(reader);
        return doc;
    }

    public static XmlElement? Find(XmlNode scope, string localName) =>
        scope.SelectSingleNode($".//*[local-name()='{localName}']") as XmlElement;

    /// <summary>The Exclusive C14N form of an element, with the namespaces it inherits declared on it.</summary>
    public static string Canonical(XmlElement element)
    {
        var doc = new XmlDocument { PreserveWhitespace = true, XmlResolver = null };
        var copy = (XmlElement)doc.ImportNode(element, true);
        foreach (var scope in element.CreateNavigator()!.GetNamespacesInScope(XmlNamespaceScope.ExcludeXml))
        {
            var name = scope.Key.Length == 0 ? "xmlns" : "xmlns:" + scope.Key;
            if (!copy.HasAttribute(name))
            {
                var declaration = doc.CreateAttribute(name, "http://www.w3.org/2000/xmlns/");
                declaration.Value = scope.Value;
                copy.SetAttributeNode(declaration);
            }
        }

        doc.AppendChild(copy);
        var transform = new XmlDsigExcC14NTransform();
        transform.LoadInput(doc);
        using var stream = (Stream)transform.GetOutput(typeof(Stream));
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    public static string Sha256Base64(string text) => Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
}
