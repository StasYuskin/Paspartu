namespace FrameTV.Core;

public enum BorderKind { Off, White, Black }

public readonly record struct BorderLayout(int Inset, int Width, int Height)
{
    public const int MaximumPercent = 20;

    public static BorderLayout Calculate(int width, int height, BorderKind border, int percent)
    {
        if (width <= 0 || height <= 0 || !Enum.IsDefined(typeof(BorderKind), border) || percent is < 0 or > MaximumPercent)
            throw new ArgumentOutOfRangeException(nameof(percent));
        int inset = border == BorderKind.Off ? 0 : (int)Math.Round(height * percent / 100.0, MidpointRounding.AwayFromZero);
        if (inset * 2 >= Math.Min(width, height)) throw new ArgumentException("Border exceeds the screen size.");
        return new BorderLayout(inset, width - 2 * inset, height - 2 * inset);
    }
}
