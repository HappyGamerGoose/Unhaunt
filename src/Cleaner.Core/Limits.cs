namespace Cleaner.Core;

/// <summary>The exact numbers from the brief ("Exact rules"). Nothing else may define a limit.</summary>
public static class Limits
{
    public static readonly TimeSpan TempFileAge = TimeSpan.FromDays(7);
    public static readonly TimeSpan DiagnosticAge = TimeSpan.FromDays(30);
    public static readonly TimeSpan RecentlyChanged = TimeSpan.FromDays(7);
    public static readonly TimeSpan PortableProgramAge = TimeSpan.FromDays(180);
    public static readonly TimeSpan IdleProjectAge = TimeSpan.FromDays(90);
    public static readonly TimeSpan HistoryAge = TimeSpan.FromDays(90);
    public static readonly TimeSpan SafetyTestAge = TimeSpan.FromDays(30);

    public const int AutopilotMaxFiles = 5_000;
    public const long AutopilotMaxBytes = 20L * 1024 * 1024 * 1024;

    public const int CaseMaxSteps = 12;
    public const int ToolResultTokens = 1_500;
    public const int StepsInFullMin = 4;
    public const int StepsInFullMax = 8;
    public const int LineTokens = 6_000;
    public const int RequestTokens = 25_000;

    // The brief also caps the cases of a scan and the questions of a plan. The owner wants one check to find everything, so
    // neither is capped: every large folder is looked at, and everything found is shown.

    /// <summary>Every folder from this size on is a case for the model.</summary>
    public const long FolderWorthALook = 100L << 20;

    public const int ItemsPerAction = 200;
    public const int ExplainChars = 200;
    public const int LearnedChars = 160;
    public const int ReadTextChars = 500;
}
