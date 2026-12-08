using Aiursoft.UiStack.Layout;

namespace Aiursoft.DocsViewer.Models.HomeViewModels;

public class IndexViewModel : UiStackLayoutViewModel
{
    public IndexViewModel()
    {
        PageTitle = "Documentation";
    }

    public bool HasReadme { get; set; }
    public string ReadmeHtml { get; set; } = string.Empty;
    public SocialMetaViewModel? SocialMeta { get; set; }
}
