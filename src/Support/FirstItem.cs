namespace Matddns.Support;

/// <summary>The content of <c>_FirstItem.cshtml</c>: a list without anything in it, or what is missing before a form can be filled in.</summary>
public sealed record FirstItem(string Icon, string Title, string? Text, string Href, string Button)
{
    public static readonly FirstItem Source = new("network", "No sources yet", "A source tells Matddns your address.", "/Sources/Edit", "New source");
    public static readonly FirstItem DomainGroup = new("globe", "No domains yet", "A domain group holds the records of one provider.", "/Domains/Edit", "New domain group");
    public static readonly FirstItem Rule = new("route", "No rules yet", "A rule keeps a record on the address of a source.", "/Rules/Edit", "New rule");

    /// <summary>There is a domain group, but no record in it.</summary>
    public static FirstItem RecordOf(string groupId) => new("globe", "No records yet", "A rule needs a record.", $"/Domains/Record?group={groupId}", "New record");
}
