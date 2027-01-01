#if RECOGNITION_REPLAY
using Android.App;
using Android.Graphics;
using Android.OS;
using Xamarin.Google.MLKit.Vision.Common;
using Xamarin.Google.MLKit.Vision.Text;
using Xamarin.Google.MLKit.Vision.Text.Chinese;

namespace AutoFlip;

[Instrumentation(Name = "cn.codex.autoflip.replay.Test", TargetPackage = "cn.codex.autoflip.replay")]
public sealed class RecognitionReplay : Instrumentation
{
    public RecognitionReplay() { }
    public RecognitionReplay(IntPtr handle, Android.Runtime.JniHandleOwnership ownership) : base(handle, ownership) { }

    public override void OnCreate(Bundle? arguments)
    {
        base.OnCreate(arguments);
        Start();
    }

    public override void OnStart()
    {
        base.OnStart();
        using var result = new Bundle();
        try
        {
            var directory = System.IO.Path.Combine(TargetContext!.FilesDir!.AbsolutePath, "replay");
            result.PutString("stream", KeywordFlipService.Replay(directory).GetAwaiter().GetResult());
            Finish(Result.Ok, result);
        }
        catch (Exception e)
        {
            result.PutString("stream", e.ToString());
            Finish(Result.Canceled, result);
        }
    }
}

public sealed partial class KeywordFlipService
{
    internal static async System.Threading.Tasks.Task<string> Replay(string directory)
    {
        using var builder = new ChineseTextRecognizerOptions.Builder();
        using var options = builder.Build();
        using var recognizer = TextRecognition.GetClient(options)!;
        var output = new System.Text.StringBuilder();
        var profile = new LayoutProfile();
        var samples = new List<AdSample>();
        var pages = new List<(ObservedPage Expected, PageObservation Page, GrayBand Band)>();
        var labels = new[]
        {
            ObservedPage.Ad, ObservedPage.Playback, ObservedPage.Ad, ObservedPage.Ad,
            ObservedPage.Ad, ObservedPage.Ad, ObservedPage.Ad, ObservedPage.Ad
        };

        foreach (var (expected, index) in labels.Select((kind, i) => (kind, i + 1)))
        {
            using var source = BitmapFactory.DecodeFile(System.IO.Path.Combine(directory, $"{index}.jpg"))
                ?? throw new InvalidDataException($"No replay image {index}.");
            var height = (int)Math.Round(source.Height * (double)GrayBand.GridWidth / source.Width);
            var wide = new PixelBox(0, height * 79 / 100, GrayBand.GridWidth, height - height * 79 / 100);
            var plan = new AdaptivePlan("replay", [RecognitionDefaults.Keyword], [], wide, wide, height, default);
            var roi = MapFromGrid(wide, plan, new PixelBox(0, 0, source.Width, source.Height));
            var band = MakeBand(source, roi, wide, height, null);
            var rail = PlaybackIcons.Region(height);
            var icons = PlaybackIcons.Match(MakeBand(source, MapFromGrid(rail, plan,
                new(0, 0, source.Width, source.Height)), rail, height, null));
            if (icons != (expected == ObservedPage.Playback))
                throw new InvalidDataException($"Unexpected playback icon result on frame {index}");
            using var bitmap = DrawAdaptiveCrop(source, roi, roi.Width, roi.Height, null);
            using var image = InputImage.FromBitmap(bitmap, 0);
            using var pending = recognizer.Process(image);
            var done = new TaskCompletionSource<Text>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var listener = new ReplayListener(done);
            pending.AddOnCompleteListener(listener);
            using var text = await done.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var page = ReadAdaptivePage(text, plan, new AdaptiveFrame(band, null, wide, true), bitmap.Width, bitmap.Height);
            output.AppendLine($"{index}: expected={expected} actual={page.Kind} line={page.Line} " +
                              $"boundary={page.Sample?.Boundary} prompt={page.Box} OCR={text.GetText()?.Replace('\n', '|')}");
            pages.Add((expected, page, band));
            if (page.Sample is not null)
                samples.Add(page.Sample);
        }

        if (samples.Count > 0)
        {
            // Repeat independently labeled replay events to exercise admission
            // thresholds; this does not claim 30 distinct real advertisements.
            foreach (var i in Enumerable.Range(0, LayoutProfile.Warmup))
                profile.Learn(samples[i % samples.Count]);
            var json = System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, LayoutProfile> { ["replay"] = profile },
                AdaptiveProfileJson.Default.DictionaryStringLayoutProfile);
            var restored = System.Text.Json.JsonSerializer.Deserialize(json, AdaptiveProfileJson.Default.DictionaryStringLayoutProfile)!["replay"];
            output.AppendLine($"profile: confirmed={restored.Confirmed}, mode={restored.CommonBoundary()}, active={restored.Active().Length}");
            var valid = restored.CommonBoundary() is >= 926 and <= 932 && restored.Active().Length >= 2;
            foreach (var (expected, _, band) in pages)
            {
                var seen = band.Match(restored.Active(), true);
                output.AppendLine($"template: expected={expected} score={seen?.Score:0.000} blocked={seen?.Blocked}");
                valid &= HongguoPage.FromTemplate(seen).Kind ==
                    (expected == ObservedPage.Playback ? ObservedPage.Unknown : ObservedPage.Ad);
                if (band == pages[3].Band)
                    valid &= seen is { Blocked: true } &&
                        new SwipeEpisode().Observe(HongguoPage.FromTemplate(seen), 1_000) == SwipeDecision.Swipe;
            }
            if (!valid)
                throw new InvalidDataException(output.ToString());
        }
        recognizer.Close();
        if (pages.Any(p => p.Expected != p.Page.Kind))
            throw new InvalidDataException(output.ToString());
        return output.ToString();
    }

    private sealed class ReplayListener(TaskCompletionSource<Text> result) :
        Java.Lang.Object, Android.Gms.Tasks.IOnCompleteListener
    {
        public void OnComplete(Android.Gms.Tasks.Task task)
        {
            if (task.IsSuccessful && task.Result is Text text)
                result.TrySetResult(text);
            else
                result.TrySetException(new InvalidOperationException(task.Exception?.Message ?? "OCR failed"));
        }
    }
}
#endif
