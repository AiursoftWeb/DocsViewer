using Aiursoft.UiStack.Layout;

namespace Aiursoft.DocsViewer.Models.HomeViewModels;

public class IndexViewModel : UiStackLayoutViewModel
{
    public IndexViewModel()
    {
        PageTitle = "Home";
    }

    public bool HasReadme { get; set; }
    public string ReadmeHtml { get; set; } = string.Empty;
    public int? DocumentId { get; set; }
    public string? MetaDescription { get; set; }
    public string? CanonicalUrl { get; set; }
}
