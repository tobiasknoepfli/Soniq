using System.Windows.Media;
using Soniq.Audio;
using Soniq.Common;

namespace Soniq.Troubleshooting;

/// <summary>An automatic repair attached to a check.</summary>
public sealed class Fix
{
    public Fix(string label, Func<Task<string>> run, bool needsAdmin = false)
    {
        Label = label;
        Run = run;
        NeedsAdmin = needsAdmin;
    }

    public string Label { get; }
    /// <summary>Performs the repair and returns a short outcome message. Throws on failure.</summary>
    public Func<Task<string>> Run { get; }
    public bool NeedsAdmin { get; }
    public string ButtonText => NeedsAdmin ? Label + " 🛡" : Label;
}

public sealed class CheckResult : ObservableObject
{
    private string? _outcome;
    private bool _fixing;
    private bool _fixed;

    public CheckResult(string title, Severity status, string detail, Fix? fix = null)
    {
        Title = title;
        Status = status;
        Detail = detail;
        Fix = fix;
    }

    public string Title { get; }
    public Severity Status { get; }
    public string Detail { get; }
    public Fix? Fix { get; }

    public bool CanFix => Fix != null && !_fixed && !_fixing;
    public bool HasFix => Fix != null;

    public string? Outcome
    {
        get => _outcome;
        set
        {
            if (Set(ref _outcome, value)) OnPropertyChanged(nameof(HasOutcome));
        }
    }

    public bool HasOutcome => !string.IsNullOrEmpty(_outcome);

    public bool IsFixing
    {
        get => _fixing;
        set
        {
            if (Set(ref _fixing, value)) OnPropertyChanged(nameof(CanFix));
        }
    }

    public bool IsFixed
    {
        get => _fixed;
        set
        {
            if (Set(ref _fixed, value)) OnPropertyChanged(nameof(CanFix));
        }
    }

    public bool NeedsAttention => Status >= Severity.Warning;

    public string Glyph => Status switch
    {
        Severity.Pass => "✓",
        Severity.Info => "i",
        Severity.Warning => "!",
        _ => "✕"
    };

    public Brush StatusBrush => Status switch
    {
        Severity.Pass => StatusBrushes.Pass,
        Severity.Info => StatusBrushes.Info,
        Severity.Warning => StatusBrushes.Warn,
        _ => StatusBrushes.Fail
    };

    public string ReportLine => $"[{Status.ToString().ToUpperInvariant(),-7}] {Title}: {Detail}" +
                                (HasOutcome ? $"  → {Outcome}" : "");
}

public static class StatusBrushes
{
    public static readonly SolidColorBrush Pass = Freeze(Color.FromRgb(0x22, 0xC5, 0x5E));
    public static readonly SolidColorBrush Info = Freeze(Color.FromRgb(0x38, 0xBD, 0xF8));
    public static readonly SolidColorBrush Warn = Freeze(Color.FromRgb(0xF5, 0x9E, 0x0B));
    public static readonly SolidColorBrush Fail = Freeze(Color.FromRgb(0xEF, 0x44, 0x44));
    public static readonly SolidColorBrush Neutral = Freeze(Color.FromRgb(0x47, 0x55, 0x69));

    public static SolidColorBrush For(Severity s) => s switch
    {
        Severity.Pass => Pass,
        Severity.Info => Info,
        Severity.Warning => Warn,
        _ => Fail
    };

    private static SolidColorBrush Freeze(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }
}
