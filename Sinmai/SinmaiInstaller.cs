using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;

namespace MajdataSync.Sinmai;

/// <summary>
/// 把一首 Majdata 曲目（含 maidata.txt / track / bg / 可选 pv）转换并安装进 Sinmai：
/// 生成 musicXXXXXX/Music.xml + MA2、SoundData 下的 acb/awb、曲绘、可选 PV，
/// 并把曲目归入“新曲”（genre 1）与自定义版本号，使其出现在新曲栏目。
/// </summary>
internal sealed class SinmaiInstaller
{
    private readonly string _templatePath;

    public SinmaiInstaller(string acbTemplatePath)
    {
        _templatePath = acbTemplatePath;
    }

    public async Task<SinmaiInstallRecord> InstallAsync(
        string gameRoot,
        SinmaiSettings settings,
        string sourceFolder,
        string chartId,
        Func<string, Task> report,
        CancellationToken cancellationToken)
    {
        var streamingAssets = SinmaiDetector.StreamingAssets(gameRoot);
        var assetRoot = Path.Combine(streamingAssets, settings.AssetDir);
        Directory.CreateDirectory(assetRoot);

        var maidataPath = Path.Combine(sourceFolder, "maidata.txt");
        if (!File.Exists(maidataPath))
        {
            throw new InvalidDataException("源文件夹缺少 maidata.txt");
        }

        await report("解析并转换谱面…");
        var maidataText = await File.ReadAllTextAsync(maidataPath, cancellationToken);
        var conversion = SinmaiChartConverter.Convert(maidataText);

        var musicId = MusicIdAllocator.Next(MusicIdAllocator.ReadExistingIds(streamingAssets));
        var musicDirName = $"music{musicId:000000}";
        var musicDir = Path.Combine(assetRoot, "music", musicDirName);
        Directory.CreateDirectory(musicDir);

        var createdFiles = new List<string>();
        try
        {
            await report($"写入 MA2（{conversion.Charts.Count} 个难度）…");
            foreach (var chart in conversion.Charts)
            {
                var ma2Name = $"{musicId:000000}_0{chart.Ma2Index}.ma2";
                var ma2Path = Path.Combine(musicDir, ma2Name);
                await File.WriteAllTextAsync(ma2Path, chart.Ma2, new UTF8Encoding(false), cancellationToken);
                createdFiles.Add(ma2Path);
            }

            await report("写入 Music.xml…");
            var musicXmlPath = Path.Combine(musicDir, "Music.xml");
            var bpm = GetBpm(maidataText);
            await WriteMusicXmlAsync(
                musicXmlPath,
                musicId,
                conversion,
                bpm,
                settings,
                cancellationToken);
            createdFiles.Add(musicXmlPath);

            await report("转换音频 → ACB/AWB…");
            var audioSource = FindAudio(sourceFolder);
            if (audioSource is null)
            {
                throw new InvalidDataException("源文件夹缺少音频文件");
            }

            var soundDir = Path.Combine(assetRoot, "SoundData");
            Directory.CreateDirectory(soundDir);
            var acbPath = Path.Combine(soundDir, $"{musicDirName}.acb");
            var awbPath = Path.Combine(soundDir, $"{musicDirName}.awb");
            await SinmaiAudioConverter.ConvertToAcbAsync(
                audioSource,
                _templatePath,
                acbPath,
                awbPath,
                conversion.PaddingSeconds,
                cancellationToken);
            createdFiles.Add(acbPath);
            if (File.Exists(awbPath))
            {
                createdFiles.Add(awbPath);
            }

            var jacketSource = FindImage(sourceFolder);
            if (jacketSource is not null)
            {
                await report("写入曲绘…");
                var jacketDir = Path.Combine(assetRoot, "AssetBundleImages", "jacket");
                Directory.CreateDirectory(jacketDir);
                var ext = Path.GetExtension(jacketSource).ToLowerInvariant();
                var jacketPath = Path.Combine(jacketDir, $"ui_jacket_{musicId:000000}{ext}");
                File.Copy(jacketSource, jacketPath, overwrite: true);
                createdFiles.Add(jacketPath);
            }

            if (settings.ConvertVideo)
            {
                var videoSource = Path.Combine(sourceFolder, "pv.mp4");
                if (File.Exists(videoSource))
                {
                    await report("写入 PV 视频…");
                    var movieDir = Path.Combine(assetRoot, "MovieData");
                    Directory.CreateDirectory(movieDir);
                    var moviePath = Path.Combine(movieDir, $"{musicId:000000}.mp4");
                    File.Copy(videoSource, moviePath, overwrite: true);
                    createdFiles.Add(moviePath);
                }
            }

            await report("写入版本实体…");
            EnsureVersionEntity(streamingAssets, settings);

            if (settings.EnableLocalJacket || settings.ConvertVideo)
            {
                TryEnableAquaMai(gameRoot);
            }

            return new SinmaiInstallRecord
            {
                ChartId = chartId,
                MusicId = musicId,
                Title = conversion.Title,
                AssetDir = settings.AssetDir,
                GameRoot = gameRoot,
                InstalledAt = DateTimeOffset.Now
            };
        }
        catch
        {
            // 失败时回滚已写入的文件，避免留下半个曲目。
            foreach (var file in createdFiles)
            {
                try
                {
                    if (File.Exists(file))
                    {
                        File.Delete(file);
                    }
                }
                catch
                {
                    // 回滚尽力而为。
                }
            }

            try
            {
                if (Directory.Exists(musicDir) && !Directory.EnumerateFileSystemEntries(musicDir).Any())
                {
                    Directory.Delete(musicDir);
                }
            }
            catch
            {
                // 回滚尽力而为。
            }

            throw;
        }
    }

    private static string? FindAudio(string folder)
    {
        foreach (var name in new[] { "track.mp3", "track.wav", "track.ogg", "track.aac", "track.m4a" })
        {
            var path = Path.Combine(folder, name);
            if (File.Exists(path))
            {
                return path;
            }
        }

        return Directory.EnumerateFiles(folder, "track.*").FirstOrDefault();
    }

    private static string? FindImage(string folder)
    {
        foreach (var name in new[] { "bg.jpg", "bg.png", "bg.jpeg", "cover.jpg", "cover.png" })
        {
            var path = Path.Combine(folder, name);
            if (File.Exists(path))
            {
                return path;
            }
        }

        return null;
    }

    private static float GetBpm(string maidataText)
    {
        // 取第一个谱面里的 (bpm) 作为展示 BPM。
        var match = System.Text.RegularExpressions.Regex.Match(maidataText, @"\((\d+(?:\.\d+)?)\)");
        return match.Success &&
               float.TryParse(match.Groups[1].Value, CultureInfo.InvariantCulture, out var bpm)
            ? bpm
            : 0f;
    }

    private static async Task WriteMusicXmlAsync(
        string path,
        int musicId,
        ChartConversionResult conversion,
        float bpm,
        SinmaiSettings settings,
        CancellationToken cancellationToken)
    {
        var xml = new StringBuilder();
        xml.Append("<?xml version=\"1.0\" encoding=\"utf-8\"?>\n");
        xml.Append("<MusicData xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\" xmlns:xsd=\"http://www.w3.org/2001/XMLSchema\">\n");
        xml.Append($"  <dataName>music{musicId:000000}</dataName>\n");
        xml.Append("  <netOpenName>\n    <id>0</id>\n    <str>Net000000</str>\n  </netOpenName>\n");
        xml.Append("  <releaseTagName>\n    <id>1</id>\n    <str>Ver1.00.00</str>\n  </releaseTagName>\n");
        xml.Append("  <disable>false</disable>\n");
        xml.Append($"  <name>\n    <id>{musicId}</id>\n    <str>{XmlEscape(conversion.Title)}</str>\n  </name>\n");
        xml.Append("  <rightsInfoName>\n    <id>0</id>\n    <str />\n  </rightsInfoName>\n");
        xml.Append($"  <sortName>{XmlEscape(conversion.Title)}</sortName>\n");
        xml.Append($"  <artistName>\n    <id>{musicId}</id>\n    <str>Majdata Sync</str>\n  </artistName>\n");
        xml.Append($"  <genreName>\n    <id>{settings.GenreId}</id>\n    <str>{XmlEscape(GenreName(settings.GenreId))}</str>\n  </genreName>\n");
        xml.Append($"  <bpm>{bpm.ToString(CultureInfo.InvariantCulture)}</bpm>\n");
        xml.Append($"  <version>{settings.MusicVersion}</version>\n");
        xml.Append($"  <AddVersion>\n    <id>{settings.VersionId}</id>\n    <str>{XmlEscape(settings.VersionName)}</str>\n  </AddVersion>\n");
        xml.Append($"  <movieName>\n    <id>{musicId}</id>\n    <str>{XmlEscape(conversion.Title)}</str>\n  </movieName>\n");
        xml.Append($"  <cueName>\n    <id>{musicId}</id>\n    <str>{XmlEscape(conversion.Title)}</str>\n  </cueName>\n");
        xml.Append("  <dresscode>false</dresscode>\n");
        xml.Append("  <eventName>\n    <id>1</id>\n    <str>無期限常時解放</str>\n  </eventName>\n");
        xml.Append("  <eventName2>\n    <id>0</id>\n    <str>解放なし</str>\n  </eventName2>\n");
        xml.Append("  <subEventName>\n    <id>1</id>\n    <str>解放なし</str>\n  </subEventName>\n");
        xml.Append("  <lockType>0</lockType>\n");
        xml.Append("  <subLockType>0</subLockType>\n");
        xml.Append("  <dotNetListView>true</dotNetListView>\n");
        xml.Append("  <notesData>\n");

        // 固定输出 6 个 Notes（BAS/ADV/EXP/MST/RE:MASTER/第6个宴会场占位）。
        // MaiChartManager 解析时按固定 6 个节点读取，少于 6 个会空引用崩溃。
        var byDifficulty = conversion.Charts.ToDictionary(c => c.GameDifficulty);
        for (var difficulty = 0; difficulty < 6; difficulty++)
        {
            byDifficulty.TryGetValue(difficulty, out var chart);
            xml.Append("    <Notes>\n");
            xml.Append($"      <file>\n        <path>{musicId:000000}_0{difficulty}.ma2</path>\n      </file>\n");
            if (chart is not null)
            {
                xml.Append($"      <level>{chart.Level}</level>\n");
                xml.Append($"      <levelDecimal>{chart.LevelDecimal}</levelDecimal>\n");
                xml.Append($"      <notesDesigner>\n        <id>999</id>\n        <str>{XmlEscape(chart.Designer)}</str>\n      </notesDesigner>\n");
                xml.Append("      <notesType>0</notesType>\n");
                xml.Append($"      <musicLevelID>{chart.LevelId}</musicLevelID>\n");
                xml.Append($"      <maxNotes>{chart.TotalNotes}</maxNotes>\n");
                xml.Append("      <isEnable>true</isEnable>\n");
            }
            else
            {
                xml.Append("      <level>0</level>\n");
                xml.Append("      <levelDecimal>0</levelDecimal>\n");
                xml.Append("      <notesDesigner>\n        <id>999</id>\n        <str />\n      </notesDesigner>\n");
                xml.Append("      <notesType>0</notesType>\n");
                xml.Append("      <musicLevelID>0</musicLevelID>\n");
                xml.Append("      <maxNotes>0</maxNotes>\n");
                xml.Append("      <isEnable>false</isEnable>\n");
            }

            xml.Append("    </Notes>\n");
        }

        xml.Append("  </notesData>\n");
        xml.Append("  <jacketFile />\n");
        xml.Append("  <thumbnailName />\n");
        xml.Append("  <rightFile />\n");
        xml.Append("  <priority>0</priority>\n");
        xml.Append("</MusicData>\n");

        await File.WriteAllTextAsync(path, xml.ToString(), new UTF8Encoding(false), cancellationToken);
    }

    private static string GenreName(int genreId) => genreId switch
    {
        1 => "新曲",
        101 => "POPSアニメ",
        102 => "niconicoボーカロイド",
        103 => "東方Project",
        104 => "ゲームバラエティ",
        105 => "maimai",
        106 => "オンゲキCHUNITHM",
        107 => "宴会場",
        _ => "新曲"
    };

    private static void EnsureVersionEntity(string streamingAssets, SinmaiSettings settings)
    {
        var versionDir = Path.Combine(
            streamingAssets,
            settings.AssetDir,
            "musicVersion",
            $"MusicVersion{settings.VersionId:000000}");
        Directory.CreateDirectory(versionDir);
        var path = Path.Combine(versionDir, "MusicVersion.xml");
        if (File.Exists(path))
        {
            return;
        }

        var name = XmlEscape(settings.VersionName);
        var contents =
            "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n" +
            "<MusicVersionData xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\" xmlns:xsd=\"http://www.w3.org/2001/XMLSchema\">\n" +
            $"  <dataName>MusicVersion{settings.VersionId:000000}</dataName>\n" +
            $"  <name>\n    <id>{settings.VersionId}</id>\n    <str>{name}</str>\n  </name>\n" +
            $"  <genreName>{name}</genreName>\n" +
            $"  <genreNameTwoLine>{name}</genreNameTwoLine>\n" +
            $"  <version>{settings.MusicVersion}</version>\n" +
            "  <Color>\n    <R>90</R>\n    <G>170</G>\n    <B>255</B>\n  </Color>\n" +
            "  <FileName>UI_CLC_TabTitle_Others</FileName>\n" +
            "  <priority>0</priority>\n" +
            "  <disable>false</disable>\n" +
            "</MusicVersionData>\n";
        File.WriteAllText(path, contents, new UTF8Encoding(false));
    }

    // 让 AquaMai 直读本地曲绘/MP4：把对应开关从注释状态打开，或写入默认值。
    private static void TryEnableAquaMai(string gameRoot)
    {
        var tomlPath = Path.Combine(gameRoot, "AquaMai.toml");
        if (!File.Exists(tomlPath))
        {
            return;
        }

        try
        {
            var text = File.ReadAllText(tomlPath);
            var original = text;
            text = EnableTomlKey(text, "[GameSystem.Assets.LoadLocalImages]", "ImageAssetsDir", "\"LocalAssets\"");
            text = EnableTomlKey(text, "[GameSystem.Assets.MovieLoader]", "LoadMp4Movie", "true");
            text = EnableTomlKey(text, "[GameSystem.Assets.MovieLoader]", "MovieAssetsDir", "\"LocalAssets\"");
            if (!string.Equals(text, original, StringComparison.Ordinal))
            {
                File.WriteAllText(tomlPath, text, new UTF8Encoding(false));
            }
        }
        catch
        {
            // 修改失败不阻断安装，用户可手动开启。
        }
    }

    private static string EnableTomlKey(string text, string section, string key, string value)
    {
        var sectionIndex = text.IndexOf(section, StringComparison.Ordinal);
        if (sectionIndex < 0)
        {
            return text;
        }

        // 找到该 section 的结束位置（下一个 [ 开头行）。
        var sectionEnd = text.IndexOf("\n[", sectionIndex + section.Length, StringComparison.Ordinal);
        var sectionText = sectionEnd < 0
            ? text[sectionIndex..]
            : text[sectionIndex..sectionEnd];

        // 优先处理已启用但值不对的行（例如 LoadMp4Movie = false）。
        var activeMatch = System.Text.RegularExpressions.Regex.Match(
            sectionText,
            $@"^(?<indent>[ \t]*){System.Text.RegularExpressions.Regex.Escape(key)}[ \t]*=[^\r\n]*$",
            System.Text.RegularExpressions.RegexOptions.Multiline);
        if (activeMatch.Success)
        {
            var activeLine = activeMatch.Value;
            var indent = activeMatch.Groups["indent"].Value;
            var replacement = $"{indent}{key} = {value}";
            if (activeLine.Trim() == replacement.Trim())
            {
                return text;
            }

            var updatedActive = sectionText[..activeMatch.Index] + replacement + sectionText[(activeMatch.Index + activeMatch.Length)..];
            var absoluteActiveEnd = sectionEnd < 0 ? text.Length : sectionEnd;
            return text[..sectionIndex] + updatedActive + text[absoluteActiveEnd..];
        }

        var commented = $"#{key} = ";
        var commentedAlt = $"#{key}=";
        var keyIndex = sectionText.IndexOf(commented, StringComparison.Ordinal);
        if (keyIndex < 0)
        {
            keyIndex = sectionText.IndexOf(commentedAlt, StringComparison.Ordinal);
        }

        string updatedSection;
        if (keyIndex >= 0)
        {
            var lineEnd = sectionText.IndexOf('\n', keyIndex);
            var line = lineEnd < 0 ? sectionText[keyIndex..] : sectionText[keyIndex..lineEnd];
            var indent = line.Length - line.TrimStart().Length;
            var prefix = sectionText[..keyIndex] + new string(' ', indent);
            var suffix = lineEnd < 0 ? "" : sectionText[lineEnd..];
            updatedSection = prefix + $"{key} = {value}" + suffix;
        }
        else
        {
            // 没有该键则追加到 section 末尾。
            var insertAt = sectionText.IndexOf('\n', sectionIndex + section.Length);
            if (insertAt < 0)
            {
                updatedSection = sectionText + $"\n{key} = {value}\n";
            }
            else
            {
                var insertPos = insertAt + 1;
                updatedSection = sectionText[..insertPos] + $"{key} = {value}\n" + sectionText[insertPos..];
            }
        }

        var absoluteEnd = sectionEnd < 0 ? text.Length : sectionEnd;
        return text[..sectionIndex] + updatedSection + text[absoluteEnd..];
    }

    private static string XmlEscape(string value) => string.IsNullOrEmpty(value)
        ? ""
        : value.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;")
            .Replace("\"", "&quot;").Replace("'", "&apos;");
}
