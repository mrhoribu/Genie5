using System.Collections.Generic;
using System.Text;
using Genie.Core.Events;
using Genie.Core.Parsing;

namespace Genie.App.Backend;

/// <summary>
/// Genie's own output (echoes, named windows, links) as the game's XML, so a
/// frontend shows it the way it shows game text. ASCII only: anything else goes
/// out as a numeric entity, because frontends disagree on the stream's encoding.
/// </summary>
internal static class FrontendMarkup
{
    /// <summary>One line for the main window. <c>{text:command}</c> becomes a link
    /// here as it does in Genie's own windows.</summary>
    public static string Line(string text, bool mono = false)
    {
        var body = Body(text);
        return mono ? $"<output class=\"mono\"/>\r\n{body}\r\n<output class=\"\"/>\r\n" : body + "\r\n";
    }

    /// <summary>A line that is one link, <c>#link</c>.</summary>
    public static string Link(string text, string command) =>
        $"<d cmd=\"{Escape(command)}\">{Escape(text)}</d>\r\n";

    /// <summary>Declares a window of a script's or plugin's.</summary>
    public static string DeclareWindow(string id, string title) =>
        $"<streamWindow id=\"{Escape(id)}\" title=\"{Escape(title)}\" location=\"right\" ifClosed=\"\" resident=\"true\"/>\r\n";

    /// <summary>Puts <paramref name="lines"/>, already markup, into a stream.</summary>
    public static string InStream(string id, string lines) =>
        $"<pushStream id=\"{Escape(id)}\"/>{lines}<popStream/>\r\n";

    public static string ClearStream(string id) => $"<clearStream id=\"{Escape(id)}\"/>\r\n";

    /// <summary>A stream id for a window name: "My Menu" is <c>genie-my-menu</c>.
    /// Prefixed so a script's window can't take over one of the game's streams.</summary>
    public static string WindowId(string name)
    {
        var id = new StringBuilder("genie-");
        foreach (var c in name.Trim().ToLowerInvariant())
            id.Append(char.IsLetterOrDigit(c) && c < 128 ? c : '-');
        return id.ToString();
    }

    private static string Body(string text)
    {
        IReadOnlyList<LinkSpan>? links = null;
        if (InlineClickMarkup.MightContain(text))
            (text, links, _, _) = InlineClickMarkup.Apply(text);
        if (links is null || links.Count == 0) return Escape(text);

        var sb  = new StringBuilder();
        var pos = 0;
        foreach (var l in links)
        {
            if (l.Start < pos) continue;
            sb.Append(Escape(text[pos..l.Start]))
              .Append("<d cmd=\"").Append(Escape(l.Command)).Append("\">")
              .Append(Escape(text.Substring(l.Start, l.Length))).Append("</d>");
            pos = l.Start + l.Length;
        }
        return sb.Append(Escape(text[pos..])).ToString();
    }

    internal static string Escape(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (var r in s.EnumerateRunes())
            switch (r.Value)
            {
                case '&':  sb.Append("&amp;");  break;
                case '<':  sb.Append("&lt;");   break;
                case '>':  sb.Append("&gt;");   break;
                case '"':  sb.Append("&quot;"); break;
                case '\n': sb.Append("\r\n");   break;
                case '\t': sb.Append('\t');     break;
                case < 32: break;   // no control characters into the frontend's parser
                case > 126: sb.Append("&#").Append(r.Value).Append(';'); break;
                default:   sb.Append((char)r.Value); break;
            }
        return sb.ToString();
    }
}
