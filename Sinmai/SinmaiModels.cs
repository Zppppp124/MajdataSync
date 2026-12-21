using System.Collections.Generic;

namespace MajdataSync.Sinmai;

/// <summary>
/// 转换成功后写入 Sinmai 的曲目记录，保存在 MajdataSync 的设置里用于展示与去重。
/// </summary>
internal sealed class SinmaiInstallRecord
{
    public string ChartId { get; set; } = "";
    public int MusicId { get; set; }
    public string Title { get; set; } = "";
    public string AssetDir { get; set; } = "A900";
    public string GameRoot { get; set; } = "";
    public DateTimeOffset InstalledAt { get; set; }
}

internal sealed class SinmaiRequest
{
    public string? ChartId { get; set; }
    public List<string> ChartIds { get; set; } = [];
}

internal sealed class SinmaiSettings
{
    public string? GameRoot { get; set; }
    public string AssetDir { get; set; } = "A900";
    public int VersionId { get; set; } = 28;
    public string VersionName { get; set; } = "Majdata同步";
    public int GenreId { get; set; } = 1;
    public int MusicVersion { get; set; } = 22001;
    public bool ConvertVideo { get; set; } = true;
    public bool EnableLocalJacket { get; set; } = true;
    public List<SinmaiInstallRecord> Installed { get; set; } = [];
}

internal sealed class SinmaiStatus
{
    public bool Detected { get; set; }
    public string? GameRoot { get; set; }
    public string? StreamingAssets { get; set; }
    public string? Error { get; set; }
    public string AssetDir { get; set; } = "A900";
    public int VersionId { get; set; } = 28;
    public string VersionName { get; set; } = "Majdata同步";
    public bool AquaMaiInstalled { get; set; }
    public int InstalledCount { get; set; }
}
