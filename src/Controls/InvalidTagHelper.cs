using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.AspNetCore.Razor.TagHelpers;

namespace Matddns.Controls;

/// <summary>
/// Marks the control of a field the server refused (<c>aria-invalid</c>), as the toolkit's script does for its own errors (FORM-24): its id is the name under
/// which the page model added the error. The message itself is drawn by <see cref="FieldTagHelper"/>.
/// </summary>
[HtmlTargetElement("input", Attributes = "id")]
[HtmlTargetElement("select", Attributes = "id")]
[HtmlTargetElement("textarea", Attributes = "id")]
public sealed class InvalidTagHelper : TagHelper
{
    [HtmlAttributeNotBound]
    [ViewContext]
    public ViewContext ViewContext { get; set; } = default!;

    /// <summary>After the helpers of the framework, which may set the id themselves.</summary>
    public override int Order => 1000;

    public override void Process(TagHelperContext context, TagHelperOutput output)
    {
        if (ErrorOf(ViewContext, output.Attributes["id"]?.Value?.ToString()) is not null)
        {
            output.Attributes.SetAttribute("aria-invalid", "true");
        }
    }

    /// <summary>The message the page model has for the field <paramref name="name"/>, or null when nothing is wrong with it.</summary>
    internal static string? ErrorOf(ViewContext view, string? name)
        => name is not null && view.ViewData.ModelState.TryGetValue(name, out var entry) && entry.Errors.Count > 0
            ? entry.Errors.Select(e => e.ErrorMessage).FirstOrDefault(m => m.Length > 0) ?? "This value is not valid."
            : null;
}
