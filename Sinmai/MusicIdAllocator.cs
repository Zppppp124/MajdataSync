using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml;

namespace MajdataSync.Sinmai;

/// <summary>
/// 与 MajdataOnline 的 MusicIdAllocator 一致：在 [5000,9999] 中挑选未被占用的最小可用 id，
/// 全部占满时从 9999 向下找空位。
/// </summary>
internal static class MusicIdAllocator
{
    public static int Next(IEnumerable<int> existingIds)
    {
        var used = new HashSet<int>();
        foreach (var id in existingIds)
        {
            used.Add(((id % 10000) + 10000) % 10000);
        }

        var candidate = 4999;
        foreach (var id in used.OrderBy(x => x))
        {
            if (candidate < id)
            {
                candidate = id;
            }
        }

        candidate++;
        if (candidate > 9999)
        {
            candidate = 9999;
            while (used.Contains(candidate))
            {
                candidate--;
            }
        }

        return candidate;
    }

    public static IEnumerable<int> ReadExistingIds(string streamingAssetsRoot)
    {
        if (!Directory.Exists(streamingAssetsRoot))
        {
            yield break;
        }

        // 扫描所有 A??? 数据目录下的 music 文件夹，避免与既有曲目 id 冲突。
        foreach (var assetDir in Directory.EnumerateDirectories(streamingAssetsRoot, "A???"))
        {
            var musicRoot = Path.Combine(assetDir, "music");
            if (!Directory.Exists(musicRoot))
            {
                continue;
            }

            foreach (var dir in Directory.EnumerateDirectories(musicRoot, "music*"))
            {
                var name = Path.GetFileName(dir);
                if (name.Length == 11 && int.TryParse(name.Substring(5), out var id))
                {
                    yield return id;
                }
            }
        }
    }
}
