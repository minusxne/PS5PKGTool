using System.Globalization;
using System.Text.RegularExpressions;
using PS5PKGTool.Core.Builders;

namespace PS5PKGTool.Core.Backends;

/// <summary>
/// Turns the LibProsperoPkg build log into stage and percent reports. Compressing the inner image is
/// nearly all of the work, and only its "data NN%" lines measure that: the planning passes before it
/// also count to 100%, within milliseconds, so they are shown as preparation without a percentage.
/// </summary>
internal sealed partial class LppProgressTranslator
{
    // Every name contains the keyword of its step in the task plan.
    private static readonly string[] StageNames =
        ["Reading source folder", "Inner image", "NAPS", "Outer PFS", "CNT", "Finalize"];
    private const string PreparingInnerImage = "Preparing inner image";

    [GeneratedRegex(@"\[stage\s+(\d+)/\d+\]")]
    private static partial Regex StageLine();

    // "[inner]   data   5% (2,469/20,752): /audio/a.wav -> 119,355 bytes (Kraken, ratio 89.0%)"
    [GeneratedRegex(@"\sdata\s+(\d{1,3})%\s+\(([\d,]+)/([\d,]+)\):\s+(.*?)\s+->\s")]
    private static partial Regex DataLine();

    [GeneratedRegex(@":\s+(\d{1,3})%")]
    private static partial Regex PercentLine();

    private readonly IProgress<SonyDebugPackageProgress>? _progress;
    private int _stage;
    private string _name = StageNames[0];
    private int _percent;

    public LppProgressTranslator(IProgress<SonyDebugPackageProgress>? progress)
    {
        _progress = progress;
        Report(string.Empty, 0, 0);
    }

    public void OnLog(string line)
    {
        if (string.IsNullOrEmpty(line)) return;

        Match marker = StageLine().Match(line);
        if (marker.Success && int.TryParse(marker.Groups[1].Value, out int number) &&
            number > _stage && number < StageNames.Length)
        {
            _stage = number;
            _name = number == 1 ? PreparingInnerImage : StageNames[number];
            _percent = 0;
            Report(string.Empty, 0, 0);
        }

        if (_stage == 1)
        {
            Match data = DataLine().Match(line);
            if (!data.Success) return;
            _name = StageNames[1];
            _percent = Math.Max(_percent, ParsePercent(data));
            Report(data.Groups[4].Value.TrimStart('/'), ParseCount(data.Groups[2].Value), ParseCount(data.Groups[3].Value));
        }
        else if (_stage > 1)
        {
            Match match = PercentLine().Match(line);
            if (!match.Success || ParsePercent(match) <= _percent) return;
            _percent = ParsePercent(match);
            Report(string.Empty, 0, 0);
        }
    }

    private void Report(string file, int item, int items) =>
        _progress?.Report(new SonyDebugPackageProgress(_name, _percent, 100, file, _percent / 100d, item, items));

    private static int ParsePercent(Match match) =>
        Math.Clamp(int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture), 0, 100);

    private static int ParseCount(string text) =>
        int.TryParse(text, NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out int value) ? value : 0;
}
