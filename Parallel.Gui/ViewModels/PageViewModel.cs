using Avalonia.Media;

namespace Parallel.Gui.ViewModels;

/// <summary>A top-level page shown in the navigation rail.</summary>
public abstract class PageViewModel : ViewModelBase
{
    public abstract string Title { get; }
    public abstract StreamGeometry Icon { get; }

    /// <summary>Called when another page navigates here, e.g. with a folder path.</summary>
    public virtual void OnNavigatedTo(object? parameter)
    {
    }

    /// <summary>Called whenever the page becomes the current page.</summary>
    public virtual void OnActivated()
    {
    }
}
