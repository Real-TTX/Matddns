using System.Net;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Html;

namespace Matddns.Support;

/// <summary>Small helpers for the markup of the MatUi toolkit: icons, the logo tile and the status pills.</summary>
public static partial class Ui
{
    [GeneratedRegex("^[a-z0-9-]+$")]
    private static partial Regex NameRegex();

    /// <summary>An icon from the page's inline sprite. The name must exist in <c>matui-icons.svg</c> (a unit test checks the pages).</summary>
    public static IHtmlContent Icon(string name, string? extraClass = null)
    {
        if (!NameRegex().IsMatch(name))
        {
            throw new ArgumentException($"'{name}' is not an icon name.", nameof(name));
        }

        var cls = string.IsNullOrEmpty(extraClass) ? "mat-icon" : $"mat-icon {extraClass}";
        return new HtmlString($"<svg class=\"{cls}\" aria-hidden=\"true\" focusable=\"false\"><use href=\"#mat-i-{name}\"></use></svg>");
    }

    /// <summary>
    /// The logo tile of the toolkit (it rounds and sizes it) with the icon of the app in it: the simple one in the menu, the one with the
    /// dots where there is room (<c>lg</c>). The files are full-bleed so that no edge of the accent shows around them.
    /// </summary>
    public static IHtmlContent Logo(string size = "md")
    {
        var file = size == "md" || size == "sm" ? "logo.svg" : "logo-detail.svg";
        return new HtmlString($"<span class=\"mat-logo mat-logo--{size}\" role=\"img\" aria-label=\"{App.Name}\"><img src=\"/img/{file}?v={Matddns.Services.BuildInfo.CacheTag}\" alt=\"\" /></span>");
    }

    /// <summary>The first letters of a name, for an avatar.</summary>
    public static string Initials(string name)
        => string.Concat(name.Split([' ', '-', '_', '.', '@'], StringSplitOptions.RemoveEmptyEntries).Take(2).Select(p => char.ToUpperInvariant(p[0])));

    /// <summary>Text with the characters of HTML escaped, for the few places that build markup in C#.</summary>
    public static string Encode(string? text) => WebUtility.HtmlEncode(text ?? string.Empty);

    /// <summary>The classes of a status pill (TABLE-03) for a state of <see cref="Labels.State(Matddns.Models.SourceGroup, Matddns.Services.SourceAttempt?)"/> or <see cref="RuleView.State"/>; anything else is neutral.</summary>
    public static string Pill(string state) => state switch
    {
        "ok" => "mat-pill mat-pill--ok",
        "err" => "mat-pill mat-pill--error",
        "failover" => "mat-pill mat-pill--warn",
        "pending" => "mat-pill mat-pill--info",
        _ => "mat-pill"
    };

    /// <summary>The tile and the icon in front of a row (LIST-15) for a state of <see cref="Pill"/>.</summary>
    public static IHtmlContent StateTile(string state)
    {
        var (tone, icon) = state switch
        {
            "ok" => (" mat-item__tile--ok", "check-circle"),
            "err" => (" mat-item__tile--error", "x-circle"),
            "failover" => (" mat-item__tile--warn", "alert"),
            "pending" => (" mat-item__tile--info", "clock"),
            _ => ("", "pause"),
        };
        return new HtmlContentBuilder().AppendHtml($"<span class=\"mat-item__tile{tone}\">").AppendHtml(Icon(icon)).AppendHtml("</span>");
    }

    /// <summary>How the toolkit's registry knows Matddns (the accent itself comes from <c>data-app</c> in <c>matui.css</c>).</summary>
    public static class App
    {
        public const string Id = "matddns";
        public const string Name = "Matddns";
        public const string Tagline = "DynDNS client with failover";
        public const string Glyph = "globe";

        /// <summary>The README, for what does not fit into a page.</summary>
        public const string Docs = "https://github.com/Real-TTX/Matddns";

        /// <summary>The accent as the toolkit registry has it; it colours the bar of the browser. A unit test compares it with <c>matui.css</c>.</summary>
        public const string Accent = "#204db6";
    }
}
