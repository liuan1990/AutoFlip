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
        foreach (var path in Directory.GetFiles(directory, "*.jpg").Order(StringComparer.Ordinal))
        {
            using var source = BitmapFactory.DecodeFile(path) ?? throw new InvalidDataException(path);
            var height = (int)Math.Round(source.Height * (double)GrayBand.GridWidth / source.Width);
            var window = new PixelBox(0, 0, GrayBand.GridWidth, height);
            var band = MakeBand(source, new(0, 0, source.Width, source.Height), window, height, null);
            using var image = InputImage.FromBitmap(source, 0);
            using var pending = recognizer.Process(image);
            var done = new TaskCompletionSource<Text>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var listener = new ReplayListener(done);
            pending.AddOnCompleteListener(listener);
            using var text = await done.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var lines = ReadAdaptiveLines(text, window, source.Width, source.Height);
            var page = PromptPage.Observe(lines, [RecognitionDefaults.Keyword], band);
            output.AppendLine($"{System.IO.Path.GetFileName(path)}: actual={page.Kind} line={page.Line} " +
                              $"boundary={page.Sample?.Boundary} prompt={page.Box} OCR={text.GetText()?.Replace('\n', '|')}");
        }
        recognizer.Close();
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
