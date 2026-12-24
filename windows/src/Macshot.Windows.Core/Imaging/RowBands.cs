namespace Macshot.Windows.Core.Imaging;

/// <summary>
/// Runs a per-row pixel operation over the rows of a frame, on as many cores as the frame
/// is worth.
/// </summary>
internal static class RowBands
{
    /// <summary>Below this many pixels a band costs more to hand out than to work through.</summary>
    private const int PixelsPerBand = 1 << 17;

    /// <param name="body">Given the first row and the row after the last.</param>
    internal static void Run(int rows, int pixelsPerRow, Action<int, int> body)
    {
        var bands = (int)Math.Min(
            Math.Min(rows, Environment.ProcessorCount),
            (long)rows * pixelsPerRow / PixelsPerBand);

        if (bands <= 1)
        {
            body(0, rows);
            return;
        }

        Parallel.For(0, bands, band => body(
            (int)((long)rows * band / bands),
            (int)((long)rows * (band + 1) / bands)));
    }
}
