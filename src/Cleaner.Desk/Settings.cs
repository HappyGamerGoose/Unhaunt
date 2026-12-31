namespace Cleaner.Desk;

/// <summary>What the Settings page holds. The API key is not here: it lives in Windows Credential Manager.</summary>
public sealed record Settings
{
    public string Address { get; init; } = "";
    public string Model { get; init; } = "";
    /// <summary>Lets a model that is not on this PC see up to 500 characters of a text file.</summary>
    public bool SendText { get; init; }
    public bool Autopilot { get; init; }
    /// <summary>When it was last switched on. Older undos do not count against it.</summary>
    public DateTime AutopilotSince { get; init; }
    /// <summary>Why it switched itself off, for the Settings page.</summary>
    public string? AutopilotNote { get; init; }
    public List<string> NeverTouch { get; init; } = [];
    /// <summary>Null until the user answered the one question of the first start.</summary>
    public bool? CheckUpdates { get; init; }

    public bool HasModel => Address.Length > 0 && Model.Length > 0;
}
