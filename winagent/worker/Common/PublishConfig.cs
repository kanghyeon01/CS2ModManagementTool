using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace Cs2mmt.Common;

public sealed class PublishConfigException : Exception
{
    public PublishConfigException(string message) : base(message) { }
}

public sealed class PublishInfo
{
    public string ModId = "", DisplayName = "", ShortDescription = "", LongDescription = "", Thumbnail = "",
        ModVersion = "", ChangeLog = "", GameVersion = "", AccessLevel = "", ForumLink = "";
    public List<string> Dependencies = new(), Tags = new(), ExternalLinks = new();
}

/// <summary>
/// Reading and editing Properties/PublishConfiguration.xml without reformatting it: the XML parser
/// only reads; every change is a targeted text replacement, so comments, line breaks and the
/// hand-written LongDescription stay exactly as they are.
/// </summary>
public static class PublishConfig
{
    public const int ShortDescriptionMax = 200;

    static string AttrEscape(string v) => v.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");
    static string TextEscape(string v) => v.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");

    static string ElementValue(XElement root, string tag)
    {
        var el = root.Element(tag);
        if (el == null) return "";
        var attr = el.Attribute("Value");
        if (attr != null) return attr.Value;
        var text = el.Nodes().TakeWhile(n => n is XText).OfType<XText>().Aggregate("", (a, t) => a + t.Value);
        return text.Trim('\r', '\n');
    }

    public static PublishInfo ReadInfo(string text)
    {
        XElement root;
        try { root = XDocument.Parse(text, LoadOptions.PreserveWhitespace).Root!; }
        catch (XmlException e) { throw new PublishConfigException("PublishConfiguration.xml is not valid XML: " + e.Message); }
        if (root.Name.LocalName != "Publish") throw new PublishConfigException($"root element is <{root.Name.LocalName}>, expected <Publish>");
        var info = new PublishInfo
        {
            ModId = ElementValue(root, "ModId"),
            DisplayName = ElementValue(root, "DisplayName"),
            ShortDescription = ElementValue(root, "ShortDescription"),
            LongDescription = ElementValue(root, "LongDescription"),
            Thumbnail = ElementValue(root, "Thumbnail"),
            ModVersion = ElementValue(root, "ModVersion"),
            ChangeLog = ElementValue(root, "ChangeLog"),
            GameVersion = ElementValue(root, "GameVersion"),
            AccessLevel = ElementValue(root, "AccessLevel"),
            ForumLink = ElementValue(root, "ForumLink"),
        };
        info.Dependencies = root.Elements("Dependency").Select(d => (string?)d.Attribute("Id") ?? "").Where(s => s != "").ToList();
        info.Tags = root.Elements("Tag").Select(d => (string?)d.Attribute("Value") ?? "").Where(s => s != "").ToList();
        info.ExternalLinks = root.Elements("ExternalLink").Select(d => (string?)d.Attribute("Url") ?? "").Where(s => s != "").ToList();
        return info;
    }

    static Regex SelfClosing(string tag) => new($"<{Regex.Escape(tag)}(\\s[^>]*?)?\\sValue=\"([^\"]*)\"([^>]*?)/>", RegexOptions.CultureInvariant);
    static Regex Paired(string tag) => new($"(<{Regex.Escape(tag)}(?:\\s[^>]*)?>)(.*?)(</{Regex.Escape(tag)}\\s*>)", RegexOptions.Singleline | RegexOptions.CultureInvariant);
    static Regex AnySelfClosing(string tag) => new($"<{Regex.Escape(tag)}(\\s[^>]*?)?/>", RegexOptions.CultureInvariant);

    public static string? GetValue(string text, string tag)
    {
        var m = SelfClosing(tag).Match(text);
        return m.Success ? m.Groups[2].Value : null;
    }

    /// <summary>Sets &lt;Tag Value="..." /&gt;. Adds the element after insertAfter when it is missing.</summary>
    public static string SetValue(string text, string tag, string value, string? insertAfter = null)
    {
        var m = SelfClosing(tag).Match(text);
        if (m.Success)
        {
            var g = m.Groups[2];
            return text.Substring(0, g.Index) + AttrEscape(value) + text.Substring(g.Index + g.Length);
        }
        if (insertAfter == null) throw new PublishConfigException($"<{tag}> not found");
        return InsertAfter(text, insertAfter, $"<{tag} Value=\"{AttrEscape(value)}\" />");
    }

    public static string? GetText(string text, string tag)
    {
        var m = Paired(tag).Match(text);
        if (!m.Success) return GetValue(text, tag);
        return m.Groups[2].Value.Replace("&lt;", "<").Replace("&gt;", ">").Replace("&amp;", "&");
    }

    /// <summary>
    /// Sets the text content of &lt;Tag&gt;...&lt;/Tag&gt;. A self-closing element becomes a paired
    /// one; a missing element is added after insertAfter.
    /// </summary>
    public static string SetText(string text, string tag, string content, string? insertAfter = null)
    {
        var escaped = TextEscape(content);
        var m = Paired(tag).Match(text);
        if (m.Success)
        {
            var g = m.Groups[2];
            return text.Substring(0, g.Index) + escaped + text.Substring(g.Index + g.Length);
        }
        var sc = AnySelfClosing(tag).Match(text);
        if (sc.Success) return text.Substring(0, sc.Index) + $"<{tag}>{escaped}</{tag}>" + text.Substring(sc.Index + sc.Length);
        if (insertAfter == null) throw new PublishConfigException($"<{tag}> not found");
        return InsertAfter(text, insertAfter, $"<{tag}>{escaped}</{tag}>");
    }

    static string InsertAfter(string text, string anchor, string element)
    {
        var m = Paired(anchor).Match(text);
        if (!m.Success) m = AnySelfClosing(anchor).Match(text);
        if (!m.Success) throw new PublishConfigException($"anchor <{anchor}> not found");
        int lineStart = m.Index == 0 ? 0 : text.LastIndexOf('\n', m.Index - 1) + 1;
        var indent = Regex.Match(text.Substring(lineStart), "^[ \t]*").Value;
        var nl = text.Contains("\r\n") ? "\r\n" : "\n";
        int end = m.Index + m.Length;
        return text.Substring(0, end) + nl + indent + element + text.Substring(end);
    }

    /// <summary>Problems that would make ModPublisher reject the upload. mode: NewVersion/Update/Publish.</summary>
    public static List<string> Validate(PublishInfo info, string mode, string? rootDir = null)
    {
        var p = new List<string>();
        if (info.DisplayName.Trim() == "") p.Add("DisplayName is empty");
        int n = info.ShortDescription.EnumerateRunes().Count(); // characters as Python counts them
        if (n < 1 || n > ShortDescriptionMax) p.Add($"ShortDescription has {n} characters; ModPublisher needs 1-{ShortDescriptionMax}");
        if (info.ModVersion.Trim() == "") p.Add("ModVersion is empty");
        else if (!Versioning.IsNumericVersion(info.ModVersion)) p.Add($"ModVersion '{info.ModVersion}' is not numeric (the game parses the UI module version as a number)");
        if (mode == "NewVersion" || mode == "Update")
        {
            if (info.ModId.Trim() == "") p.Add("ModId is empty: the first upload (Publish) has to be done by hand");
            if (info.ChangeLog.Trim() == "") p.Add("ChangeLog is empty (NewVersion and Update need one)");
        }
        if (mode == "Publish" && info.ModId.Trim() != "") p.Add("ModId is already set; a first Publish needs an empty ModId");
        if (rootDir != null && info.Thumbnail != "" && !File.Exists(Path.Combine(rootDir, info.Thumbnail)))
            p.Add($"Thumbnail {info.Thumbnail} does not exist");
        return p;
    }
}
