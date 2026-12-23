using System.Globalization;

namespace JoyConEsp.Companion.Firmware.Flashing;

/// <summary>
/// Turns flasher steps into <see cref="FlashProgress"/> with an overall fraction weighted by image size:
/// 0–8 % connecting, 8–98 % erase/write/verify (by bytes), 98–100 % restart. Throttled to 0.1 % steps.
/// </summary>
internal sealed class FlashProgressReporter
{
    private const double WriteBandStart = 0.08;
    private const double WriteBandEnd = 0.98;

    private readonly IProgress<FlashProgress>? _progress;
    private readonly IReadOnlyList<FirmwareImage> _images;
    private readonly long[] _starts;
    private readonly long _total;
    private int _lastPermille = -1;
    private FlashStage? _lastStage;
    private string? _lastMessage;

    public FlashProgressReporter(IProgress<FlashProgress>? progress, IReadOnlyList<FirmwareImage> imagesInFlashOrder)
    {
        _progress = progress;
        _images = imagesInFlashOrder;
        _starts = new long[_images.Count];
        long sum = 0;
        for (var i = 0; i < _images.Count; i++)
        {
            _starts[i] = sum;
            sum += _images[i].Data.Length;
        }

        _total = Math.Max(1, sum);
    }

    public static string FriendlyName(string imageName) => imageName switch
    {
        "app" => "firmware",
        "bootloader" => "bootloader",
        "partition-table" => "partition table",
        "otadata" or "ota_data_initial" => "OTA data",
        _ => imageName,
    };

    public void Report(FlashStage stage, double fraction, string message, long bytesDone = 0, bool force = false)
    {
        if (_progress is null)
        {
            return;
        }

        var permille = (int)Math.Round(Math.Clamp(fraction, 0, 1) * 1000);
        if (!force && stage == _lastStage && permille == _lastPermille && message == _lastMessage)
        {
            return;
        }

        _lastStage = stage;
        _lastPermille = permille;
        _lastMessage = message;
        _progress.Report(new FlashProgress(stage, Math.Clamp(fraction, 0, 1), message, bytesDone, _total));
    }

    /// <summary>Progress within image <paramref name="index"/>: <paramref name="within"/> is 0..1 of the stage.</summary>
    public void Image(int index, FlashStage stage, double within)
    {
        var image = _images[index];
        within = Math.Clamp(within, 0, 1);
        var share = image.Data.Length / (double)_total;
        var start = _starts[index] / (double)_total;
        var sub = stage switch
        {
            FlashStage.Erasing => 0.10 * within,
            FlashStage.Writing => 0.10 + (0.82 * within),
            _ => 0.92 + (0.08 * within),
        };

        var overall = WriteBandStart + ((WriteBandEnd - WriteBandStart) * (start + (share * sub)));
        var bytes = _starts[index] + stage switch
        {
            FlashStage.Erasing => 0,
            FlashStage.Writing => (long)(image.Data.Length * within),
            _ => image.Data.Length,
        };

        var name = FriendlyName(image.Name);
        var message = stage switch
        {
            FlashStage.Erasing => $"Erasing space for the {name}…",
            FlashStage.Writing => string.Create(CultureInfo.InvariantCulture, $"Writing {name}… {(int)(overall * 100)}%"),
            _ => $"Verifying the {name}…",
        };

        Report(stage, overall, message, bytes);
    }
}
