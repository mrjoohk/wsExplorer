using PWE.Core.Abstractions;
using PWE.Core.Domain;

namespace PWE.App.ViewModels;

/// <summary>
/// One explorer tab (B2-02). Each tab has its own navigation controller (history, generation, snapshot) and name filter;
/// the file list, tree selection and watcher follow the active tab only.
/// </summary>
public sealed class ExplorerTabViewModel : ObservableObject
{
    private string title = "(빈 탭)", toolTip = "아직 폴더를 열지 않은 탭", color = "#94A3B8";
    private bool isActive;

    internal ExplorerTabViewModel(INavigationController navigation, bool ownsNavigation)
    {
        Navigation = navigation;
        OwnsNavigation = ownsNavigation;
    }

    public Guid Id { get; } = Guid.NewGuid();
    internal INavigationController Navigation { get; }
    /// <summary>False for the controller the app composed (it is disposed with the app services, not when the tab closes).</summary>
    internal bool OwnsNavigation { get; }
    internal Action<NavigationState>? Handler { get; set; }
    /// <summary>The tab's name filter while it is not the active tab.</summary>
    internal string Filter { get; set; } = "";
    /// <summary>Where the tab is, or where it goes when first shown (a restored or new tab).</summary>
    public Location? Location { get; private set; }

    public string Title { get => title; private set { title = value; Changed(); } }
    public string ToolTip { get => toolTip; private set { toolTip = value; Changed(); } }
    public string Color { get => color; private set { color = value; Changed(); } }
    public bool IsActive { get => isActive; internal set { isActive = value; Changed(); } }

    /// <summary>Sets the location and the text shown for it. Returns true when the location changed.</summary>
    internal bool SetLocation(Location? location, ProjectRegistration? project)
    {
        bool moved = location != Location;
        Location = location;
        if (location is null || project is null)
        {
            Title = "(빈 탭)"; ToolTip = "아직 폴더를 열지 않은 탭"; Color = "#94A3B8";
            return moved;
        }
        var relative = location.RelativePath;
        Title = relative.Length == 0 ? project.DisplayName : Path.GetFileName(relative.TrimEnd('\\'));
        ToolTip = project.DisplayName + (relative.Length == 0 ? "" : "\\" + relative) + Environment.NewLine + Path.Combine(project.Path, relative);
        Color = project.Color;
        return moved;
    }
}
