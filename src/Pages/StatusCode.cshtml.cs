using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Matddns.Pages;

/// <summary>Says what an error status means (Program.cs runs the request again on this page); the status of the answer stays.</summary>
public class StatusCodeModel : PageModel
{
    public int? Code { get; private set; }
    public string Title { get; private set; } = "";
    public string Message { get; private set; } = "";
    public string Icon { get; private set; } = "";

    public void OnGet(int? code)
    {
        Code = code;
        (Title, Message, Icon) = code switch
        {
            404 => ("Page not found", "This address does not exist.", "compass"),
            429 => ("Too many requests", "Please wait a few minutes and try again.", "clock"),
            _ => ("Something went wrong", "The page could not be shown.", "alert"),
        };
    }
}
