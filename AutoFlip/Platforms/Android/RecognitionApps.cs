using Android.Content;
using Android.Content.PM;
using Microsoft.Maui.Storage;

namespace AutoFlip;

internal static class RecognitionApps
{
    private const string PackagesKey = "autoflip.recognitionPackages";

    internal static string Read() => Preferences.Get(PackagesKey, "");

    internal static HashSet<string> Parse(string value) =>
        new(value.Split('\n', StringSplitOptions.RemoveEmptyEntries), StringComparer.Ordinal);

    internal static void Save(IEnumerable<string> packages) =>
        Preferences.Set(PackagesKey, string.Join('\n', packages.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)));

    internal static IReadOnlyList<Choice> List(Context context)
    {
        var manager = context.PackageManager;
        if (manager is null)
            return [];

        var homePackages = new HashSet<string>(StringComparer.Ordinal);
        using var home = new Intent(Intent.ActionMain).AddCategory(Intent.CategoryHome);
        foreach (var entry in manager.QueryIntentActivities(home, (PackageInfoFlags)0))
        {
            using var item = entry;
            if (item.ActivityInfo?.PackageName is { } name)
                homePackages.Add(name);
        }

        var apps = new Dictionary<string, Choice>(StringComparer.Ordinal);
        using var launcher = new Intent(Intent.ActionMain).AddCategory(Intent.CategoryLauncher);
        foreach (var entry in manager.QueryIntentActivities(launcher, (PackageInfoFlags)0))
        {
            using var item = entry;
            using var activity = item.ActivityInfo;
            if (activity?.PackageName is not { } name || name == context.PackageName ||
                homePackages.Contains(name) || apps.ContainsKey(name))
                continue;

            apps.Add(name, new(name, activity.ApplicationInfo?.LoadLabel(manager) ?? name));
        }

        return apps.Values.OrderBy(app => app.Label, StringComparer.CurrentCulture)
            .ThenBy(app => app.Package, StringComparer.Ordinal).ToArray();
    }

    internal sealed record Choice(string Package, string Label);
}
