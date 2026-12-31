using Cleaner.Core;

namespace Cleaner.Policy;

/// <summary>The only registry places this app may ever change. Everything else is refused.</summary>
public static class RegistryPlaces
{
    private const string Current = @"Software\Microsoft\Windows\CurrentVersion\";

    private static readonly HashSet<string> NeverPublishers = new(StringComparer.OrdinalIgnoreCase)
    {
        "Microsoft", "Classes", "Policies", "Wow6432Node", "RegisteredApplications", "Clients", "ODBC", "Windows",
    };

    public enum Place { None, Uninstall, Run, AppPath, FileMenu, FileHandler, Application, Publisher, Product }

    public static Place Classify(string? raw, string? valueName)
    {
        var key = RegPath.Normalize(raw);
        if (key is null) return Place.None;
        var sub = RegPath.SubPath(key);
        var isValue = valueName is not null;

        if (Child(sub, Current + "Uninstall")) return isValue ? Place.None : Place.Uninstall;
        if (Is(sub, Current + "Run") || Is(sub, Current + "RunOnce")) return isValue && valueName!.Length > 0 ? Place.Run : Place.None;
        if (Child(sub, Current + "App Paths")) return isValue ? Place.None : Place.AppPath;
        if (Child(sub, @"Software\Classes\*\shell")) return isValue ? Place.None : Place.FileMenu;
        if (Child(sub, @"Software\Classes\*\shellex\ContextMenuHandlers")) return isValue ? Place.None : Place.FileHandler;
        if (Child(sub, @"Software\Classes\Applications")) return isValue ? Place.None : Place.Application;

        var parts = sub.Split('\\');
        if (parts.Length is 2 or 3 && parts[0].Equals("Software", StringComparison.OrdinalIgnoreCase)
            && !isValue && !NeverPublishers.Contains(parts[1].Trim())) return parts.Length == 2 ? Place.Publisher : Place.Product;
        return Place.None;
    }

    public static string? WhyProtected(string? key, string? valueName, Reason reason)
    {
        var place = Classify(key, valueName);
        return place switch
        {
            Place.None => "This is not one of the registry places Unhaunt may change",
            Place.Publisher or Place.Product when reason != Reason.LeftoverOfRemovedApp =>
                "An app’s own key may only go when the app is proven to be removed",
            Place.Run when reason is not (Reason.DeadSystemEntry or Reason.LeftoverOfRemovedApp) => "A startup entry needs its own check",
            _ => null,
        };
    }

    private static bool Is(string sub, string place) => sub.Equals(place, StringComparison.OrdinalIgnoreCase);

    private static bool Child(string sub, string place) =>
        sub.Length > place.Length + 1 && sub.StartsWith(place + "\\", StringComparison.OrdinalIgnoreCase)
        && sub.IndexOf('\\', place.Length + 1) < 0;
}
