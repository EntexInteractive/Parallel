using Parallel.Gui.ViewModels;

namespace Parallel.Gui.Services;

/// <summary>Lets pages ask the shell to switch to another page, optionally passing a parameter (e.g. a path).</summary>
public sealed class NavigationService
{
    public event Action<Type, object?>? NavigationRequested;

    public void NavigateTo<TPage>(object? parameter = null) where TPage : PageViewModel =>
        NavigationRequested?.Invoke(typeof(TPage), parameter);
}
