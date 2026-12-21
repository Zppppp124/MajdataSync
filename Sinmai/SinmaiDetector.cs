using System.IO;
using System.Linq;

namespace MajdataSync.Sinmai;

/// <summary>
/// 识别 Sinmai（maimai DX 模拟器）游戏目录并推导 StreamingAssets 路径。
/// 与 MajdataPlay 的 MaiCharts 结构不同，这里要求存在 Sinmai.exe 或 Sinmai_Data/StreamingAssets。
/// </summary>
internal static class SinmaiDetector
{
    public static string? Normalize(string? selectedPath)
    {
        if (string.IsNullOrWhiteSpace(selectedPath))
        {
            return null;
        }

        string full;
        try
        {
            full = Path.GetFullPath(selectedPath.Trim().Trim('"'));
        }
        catch
        {
            return null;
        }

        if (File.Exists(full))
        {
            full = Path.GetDirectoryName(full) ?? full;
        }

        if (!Directory.Exists(full))
        {
            return null;
        }

        if (IsGameRoot(full))
        {
            return full;
        }

        // 允许用户选择 Package 目录（Sinmai.exe 所在处）或 StreamingAssets 内部。
        var streamingAssets = Path.Combine(full, "Sinmai_Data", "StreamingAssets");
        if (Directory.Exists(streamingAssets))
        {
            return full;
        }

        var parent = Directory.GetParent(full)?.FullName;
        if (parent is not null && IsGameRoot(parent))
        {
            return parent;
        }

        return null;
    }

    public static bool IsGameRoot(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
        {
            return false;
        }

        var exe = Path.Combine(path, "Sinmai.exe");
        if (File.Exists(exe))
        {
            return true;
        }

        return Directory.Exists(Path.Combine(path, "Sinmai_Data", "StreamingAssets"));
    }

    public static string StreamingAssets(string gameRoot) =>
        Path.Combine(gameRoot, "Sinmai_Data", "StreamingAssets");

    public static bool HasAquaMai(string gameRoot) =>
        File.Exists(Path.Combine(gameRoot, "Mods", "AquaMai.dll"));

    // 只做轻量探测：从提示路径向上回溯几层，避免扫描整盘拖慢界面。
    public static string? DetectNearby(string? hintPath)
    {
        if (string.IsNullOrWhiteSpace(hintPath))
        {
            return null;
        }

        try
        {
            var normalized = Normalize(hintPath);
            if (normalized is not null)
            {
                return normalized;
            }

            var directory = new DirectoryInfo(Path.GetFullPath(hintPath));
            for (var depth = 0; depth < 4 && directory is not null; depth++)
            {
                foreach (var child in SafeEnumerateDirs(directory.FullName))
                {
                    if (IsGameRoot(child))
                    {
                        return child;
                    }
                }

                directory = directory.Parent;
            }
        }
        catch
        {
            // 探测失败时回退到手动选择。
        }

        return null;
    }

    private static IEnumerable<string> SafeEnumerateDirs(string path)
    {
        try
        {
            return Directory.EnumerateDirectories(path).Take(200).ToArray();
        }
        catch
        {
            return [];
        }
    }
}
