using Matddns.Models;
using Matddns.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Matddns.Pages.Users;

public class EditModel : PageModel
{
    private readonly ConfigService _config;
    private readonly AuthService _auth;
    public EditModel(ConfigService config, AuthService auth)
    {
        _config = config;
        _auth = auth;
    }

    public string? Username { get; private set; } // null = new
    public bool IsNew => Username == null;

    /// <summary>The name typed for a new user, shown again when it was refused (a password never is).</summary>
    public string? TypedName { get; private set; }
    public bool IsCurrentUser => string.Equals(Username, User.Identity?.Name, StringComparison.OrdinalIgnoreCase);

    [TempData] public string? Notice { get; set; }
    [TempData] public string? Error { get; set; }

    public IActionResult OnGet(string? name)
    {
        if (!string.IsNullOrEmpty(name))
        {
            Username = StoredName(name);
            if (Username == null) return Unknown();
        }
        return Page();
    }

    private string? StoredName(string? name) => _config.Read(c => c.Users.FirstOrDefault(x => x.Username.Equals(name, StringComparison.OrdinalIgnoreCase))?.Username);

    private IActionResult Unknown()
    {
        Error = "User not found.";
        return RedirectToPage("Index");
    }

    private static readonly string TooShort = $"Please use at least {AuthService.MinPasswordLength} characters.";

    public IActionResult OnPostCreate(string? NewUsername, string? NewPassword)
    {
        var nm = (NewUsername ?? "").Trim();
        TypedName = nm;
        if (nm.Length == 0) ModelState.AddModelError(nameof(NewUsername), "Please enter a username.");
        else if (StoredName(nm) != null) ModelState.AddModelError(nameof(NewUsername), $"There is already a user {nm}.");
        if (string.IsNullOrEmpty(NewPassword)) ModelState.AddModelError(nameof(NewPassword), "Please enter a password.");
        else if (NewPassword.Length < AuthService.MinPasswordLength) ModelState.AddModelError(nameof(NewPassword), TooShort);
        if (!ModelState.IsValid) return Page();

        _config.Mutate(c => c.Users.Add(new UserAccount { Username = nm, PasswordHash = _auth.Hash(NewPassword!) }));
        Notice = $"User {nm} saved.";
        return RedirectToPage("Index");
    }

    public async Task<IActionResult> OnPostSaveAsync(string Name, string? NewPassword)
    {
        Username = StoredName(Name);
        if (Username == null) return Unknown();
        if (!string.IsNullOrEmpty(NewPassword))
        {
            if (NewPassword.Length < AuthService.MinPasswordLength)
            {
                ModelState.AddModelError(nameof(NewPassword), TooShort);
                return Page();
            }
            _config.Mutate(c =>
            {
                var u = c.Users.FirstOrDefault(x => x.Username.Equals(Name, StringComparison.OrdinalIgnoreCase));
                if (u != null) u.PasswordHash = _auth.Hash(NewPassword);
            });
            Notice = $"The new password of {Name} is saved.";

            // The password change invalidates this account's sessions; re-issue our own so the editor stays signed in.
            if (string.Equals(Name, User.Identity?.Name, StringComparison.OrdinalIgnoreCase))
            {
                // through the one place that starts a session, with the ID token and the sid of MatIdentity it had: the sign-out still reaches MatIdentity
                // and a back-channel logout still ends this session
                var self = _config.Current.Users.First(u => u.Username.Equals(Name, StringComparison.OrdinalIgnoreCase));
                await Platform.MatddnsSession.StartAsync(HttpContext, self, Platform.MatddnsSession.IdTokenOf(User), User.FindFirst(Platform.MatddnsSession.SessionIdClaim)?.Value);
            }
        }
        else
        {
            Notice = $"User {Name} saved.";
        }
        return RedirectToPage("Edit", new { name = Name });
    }

    public IActionResult OnPostDelete(string Name)
    {
        // cannot delete the account you are logged in as (lock-out protection)
        if (string.Equals(Name, User.Identity?.Name, StringComparison.OrdinalIgnoreCase))
        {
            Error = "You cannot delete your own account.";
            return RedirectToPage("Edit", new { name = Name });
        }
        _config.Mutate(c =>
        {
            if (c.Users.Count > 1)
                c.Users.RemoveAll(u => u.Username.Equals(Name, StringComparison.OrdinalIgnoreCase));
        });
        Notice = $"User {Name} deleted.";
        return RedirectToPage("Index");
    }
}
