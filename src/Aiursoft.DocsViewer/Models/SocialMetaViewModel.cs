namespace Aiursoft.DocsViewer.Models;

public class SocialMetaViewModel
{
    public string Type { get; init; } = "website";
    public string Title { get; init; } = string.Empty;
    public string? Description { get; init; }
    public string? Url { get; init; }
    public string? SiteName { get; init; }
    public string? ImageUrl { get; init; }
    public string TwitterCard { get; init; } = "summary";
}
