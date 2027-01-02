using System.Text.Json;
using System.Threading.Channels;

namespace AutoFlip;

// One writer per process owns the editable profiles and their JSON file.
// Recognition only reads published snapshots and never waits for disk.
internal sealed class AdaptiveProfileStore : IAsyncDisposable
{
    private const int MaxProfiles = 12;
    private readonly Channel<(string Key, AdSample Sample)> _updates =
        Channel.CreateBounded<(string, AdSample)>(new BoundedChannelOptions(64)
        {
            SingleReader = true,
            FullMode = BoundedChannelFullMode.Wait
        });
    private readonly Task _worker;
    private IReadOnlyDictionary<string, LayoutProfile>? _snapshot;

    public AdaptiveProfileStore(string path, Action<int, int>? progress = null, Action<string>? warning = null)
        : this(() => path, progress, warning)
    {
    }

    public AdaptiveProfileStore(Func<string> path, Action<int, int>? progress = null, Action<string>? warning = null)
    {
        _worker = Task.Run(() => Run(path, progress, warning));
    }

    public IReadOnlyDictionary<string, LayoutProfile>? Snapshot => Volatile.Read(ref _snapshot);
    public bool TryLearn(string key, AdSample sample) => _updates.Writer.TryWrite((key, sample));

    private async Task Run(Func<string> pathProvider, Action<int, int>? progress, Action<string>? warning)
    {
        string? path = null;
        try { path = pathProvider(); }
        catch (Exception e) { warning?.Invoke($"Could not find layout profile directory: {e.Message}"); }

        var profiles = path is not null ? Load(path, warning) : new(StringComparer.Ordinal);
        Publish(profiles);
        while (await _updates.Reader.WaitToReadAsync().ConfigureAwait(false))
        {
            // Limit a batch so a continuous stream can never starve persistence.
            for (var count = 0; count < 64 && _updates.Reader.TryRead(out var update); count++)
            {
                if (!profiles.TryGetValue(update.Key, out var profile))
                {
                    if (profiles.Count >= MaxProfiles)
                        profiles.Remove(profiles.OrderBy(entry => entry.Value.Confirmed).First().Key);
                    profiles[update.Key] = profile = new LayoutProfile();
                }
                var before = profile.Active().Length;
                profile.Learn(update.Sample);
                var after = profile.Active().Length;
                if (after != before || profile.Confirmed % 5 == 0)
                    progress?.Invoke(profile.Confirmed, after);
            }
            Publish(profiles);
            if (path is null) continue;
            try
            {
                var temporary = path + ".tmp";
                using (var stream = File.Create(temporary))
                    JsonSerializer.Serialize(stream, profiles, AdaptiveProfileJson.Default.DictionaryStringLayoutProfile);
                File.Move(temporary, path, overwrite: true);
            }
            catch (Exception e)
            {
                warning?.Invoke($"Could not save layout profiles: {e.Message}");
            }
        }
    }

    private void Publish(Dictionary<string, LayoutProfile> profiles)
    {
        // The shape records and their pixel arrays are read-only after creation.
        // Copy the two lists, which are the only collections changed by Learn.
        var snapshot = new Dictionary<string, LayoutProfile>(profiles.Count, StringComparer.Ordinal);
        foreach (var (key, profile) in profiles)
            snapshot.Add(key, new()
            {
                Confirmed = profile.Confirmed,
                Boundaries = [.. profile.Boundaries],
                Shapes = [.. profile.Shapes]
            });
        Volatile.Write(ref _snapshot, snapshot);
    }

    private static Dictionary<string, LayoutProfile> Load(string path, Action<string>? warning)
    {
        try
        {
            using var stream = File.OpenRead(path);
            var data = JsonSerializer.Deserialize(stream, AdaptiveProfileJson.Default.DictionaryStringLayoutProfile);
            var profiles = new Dictionary<string, LayoutProfile>(StringComparer.Ordinal);
            if (data is null) return profiles;
            foreach (var (key, profile) in data)
            {
                if (profile is null || profile.Confirmed < 0)
                    continue;
                profile.Boundaries = profile.Boundaries?.Where(y => y is >= 0 and <= 1000).TakeLast(48).ToList() ?? [];
                profile.Shapes = profile.Shapes?.Where(s => s is not null && !string.IsNullOrEmpty(s.Line) &&
                    s.Box is { Width: > 0, Height: > 0 } && s.Pixels is { Length: 0 or GrayBand.ShapeSize } &&
                    s.Confirmed > 0).Take(20).ToList() ?? [];
                profiles[key] = profile;
                if (profiles.Count == MaxProfiles) break;
            }
            return profiles;
        }
        catch (FileNotFoundException) { }
        catch (Exception e)
        {
            warning?.Invoke($"Could not load layout profiles: {e.Message}");
        }
        return new(StringComparer.Ordinal);
    }

    public async ValueTask DisposeAsync()
    {
        _updates.Writer.TryComplete();
        await _worker.ConfigureAwait(false);
    }
}
