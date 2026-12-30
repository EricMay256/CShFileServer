using System.ComponentModel.DataAnnotations;

namespace TestProject.Configuration;

/// <summary>Recursive folder totals (FileSystem/FolderStats). Bound from the "FolderStats" section.</summary>
public sealed class FolderStatsOptions
{
    public const string Section = "FolderStats";

    /// <summary>Off: no background scan, no watcher, no state file; folders show no totals.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Above this many folders the totals are switched off rather than using unbounded memory (~200 bytes each).</summary>
    [Range(1, int.MaxValue)] public int MaxFolders { get; set; } = 1_000_000;

    /// <summary>
    /// Where the saved totals live; one file per root. Default: the user's local app data folder, never inside the
    /// root (it would be browsable and could be uploaded over).
    /// </summary>
    public string StateDirectory { get; set; } =
        Path.Join(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TestProject");

    /// <summary>How long after the last change the state file is written.</summary>
    [Range(typeof(TimeSpan), "00:00:00.100", "01:00:00")] public TimeSpan SaveDelay { get; set; } = TimeSpan.FromSeconds(5);
}
