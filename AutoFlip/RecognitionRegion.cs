namespace AutoFlip;

internal static class RecognitionRegion
{
    public static (int Top, int Height) GetCrop(int screenHeight, string region, int customTop)
    {
        var third = Math.Max(1, screenHeight / 3);
        return region switch
        {
            "Top" => (0, third),
            "Bottom" or "Auto" => (screenHeight - third, third),
            "Custom" => GetBottomBand(screenHeight, customTop),
            _ => ((screenHeight - third) / 2, third)
        };
    }

    private static (int Top, int Height) GetBottomBand(int screenHeight, int topPermille)
    {
        var top = (int)(screenHeight * (long)Math.Clamp(topPermille, 0, 990) / 1000);
        return (top, screenHeight - top);
    }
}
