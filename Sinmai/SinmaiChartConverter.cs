using System.Collections.Generic;
using System.Linq;
using MuConvert.mai;
using MuConvert.utils;
using Rationals;

namespace MajdataSync.Sinmai;

internal sealed class ConvertedChart
{
    public int MaidataLevel { get; init; }
    public int GameDifficulty { get; init; }
    public int Ma2Index { get; init; }
    public string Ma2 { get; init; } = "";
    public int TotalNotes { get; init; }
    public bool IsDx { get; init; }
    public int Level { get; init; }
    public int LevelDecimal { get; init; }
    public int LevelId { get; init; }
    public string Designer { get; init; } = "";
}

internal sealed class ChartConversionResult
{
    public List<ConvertedChart> Charts { get; init; } = [];
    public bool IsDx { get; init; }
    public string Title { get; init; } = "";
    public float PaddingSeconds { get; init; }
    public List<string> Warnings { get; init; } = [];
}

/// <summary>
/// 使用开源 MuConvert 把 maidata.txt 的每个难度解析并转换成 MA2，
/// 复刻 MaiChartManager 的难度映射、定数换算与小节偏移逻辑。
/// </summary>
internal static class SinmaiChartConverter
{
    public static ChartConversionResult Convert(string maidataText)
    {
        var maidata = new Maidata(maidataText);
        var levelKeys = maidata.Levels.Keys.ToList();
        var mapping = MapMaidataLevelToGame(levelKeys);

        var parsed = new List<(int maidataLevel, int gameDifficulty, MaiChart chart, string? levelText, string? designer, List<Alert> alerts)>();
        var warnings = new List<string>();
        var isDx = false;

        foreach (var (maidataLevel, level) in maidata.Levels)
        {
            if (!mapping.TryGetValue(maidataLevel, out var gameDifficulty))
            {
                warnings.Add($"难度 {maidataLevel} 无法映射到游戏难度，已跳过");
                continue;
            }

            // 2/3 级（BAS/ADV）需要用 bigTouch 解析，其余用普通模式。
            var bigTouch = maidataLevel is 2 or 3;
            var parser = new SimaiParser(bigTouch, maidata.ClockCount);
            MaiChart chart;
            List<Alert> alerts;
            try
            {
                (chart, alerts) = parser.Parse(level.Inote);
            }
            catch (ConversionException ex)
            {
                warnings.Add($"难度 {maidataLevel} 解析失败：{ex.Message}");
                continue;
            }

            if (chart.TotalNotes == 0)
            {
                warnings.Add($"难度 {maidataLevel} 没有音符，已跳过");
                continue;
            }

            isDx |= chart.IsDxChart;
            parsed.Add((maidataLevel, gameDifficulty, chart, level.Level, level.NoteDesigner, alerts));
        }

        if (parsed.Count == 0)
        {
            throw new InvalidDataException("没有可导入的难度");
        }

        var padding = CalcPadding(parsed.Select(p => p.chart).ToList());
        var audioPadding = padding.Seconds - maidata.First;

        var charts = new List<ConvertedChart>();
        foreach (var (maidataLevel, gameDifficulty, chart, levelText, designer, _) in parsed)
        {
            if (padding.BarShift != 0)
            {
                chart.Shift(new Rational(padding.BarShift), padding.StartBpm);
            }

            var (ma2, _) = new MA2Generator().Generate(chart);
            ParseLevel(levelText ?? maidata.GetValueOrDefault($"lv_{maidataLevel}"), out var level, out var levelDecimal);

            charts.Add(new ConvertedChart
            {
                MaidataLevel = maidataLevel,
                GameDifficulty = gameDifficulty,
                Ma2Index = gameDifficulty,
                Ma2 = ma2,
                TotalNotes = chart.TotalNotes,
                IsDx = chart.IsDxChart,
                Level = level,
                LevelDecimal = levelDecimal,
                LevelId = GetLevelId((int)Math.Round(level * 10.0 + levelDecimal)),
                Designer = string.IsNullOrWhiteSpace(designer)
                    ? maidata.GetValueOrDefault($"des_{maidataLevel}") ?? maidata.GetValueOrDefault("des") ?? ""
                    : designer!
            });
        }

        return new ChartConversionResult
        {
            Charts = charts,
            IsDx = isDx,
            Title = maidata.Title,
            PaddingSeconds = audioPadding,
            Warnings = warnings
        };
    }

    private sealed class PaddingInfo
    {
        public float Seconds { get; init; }
        public int BarShift { get; init; }
        public decimal StartBpm { get; init; }
    }

    // 复刻 MaiChartManager 的 CalcChartPadding：以所有难度里“首拍前偏移”的最大值为准，
    // 超过 0.01s 时整体平移一小节并把该小节时长作为音频补白。
    private static PaddingInfo CalcPadding(List<MaiChart> charts)
    {
        var bestSeconds = 0.0;
        var bestBpm = 0m;
        var bestBar = Rational.Zero;
        foreach (var chart in charts)
        {
            var startBpm = chart.StartBpm;
            var barBefore = (Rational.One - chart.StartTime.InvariantBar).CanonicalForm;
            var seconds = (double)(barBefore * (240 / (Rational)startBpm));
            if (seconds > bestSeconds)
            {
                bestSeconds = seconds;
                bestBpm = startBpm;
                bestBar = barBefore;
            }
        }

        if (bestBar > Rational.Zero && bestSeconds > 0.01 && bestBpm != 0)
        {
            return new PaddingInfo
            {
                Seconds = (float)(240.0 / (double)bestBpm),
                BarShift = 1,
                StartBpm = bestBpm
            };
        }

        return new PaddingInfo { Seconds = 0f, BarShift = 0, StartBpm = 0m };
    }

    // 复刻 MaiChartManager 的 MapMaidataLevelToGame。
    private static Dictionary<int, int> MapMaidataLevelToGame(List<int> levels)
    {
        var map = new Dictionary<int, int>();
        var used = new bool[5];
        for (var level = 2; level <= 6; level++)
        {
            if (levels.Contains(level))
            {
                map[level] = level - 2;
                used[level - 2] = true;
            }
        }

        var fallback = new (int[] Levels, int[] Targets)[]
        {
            (new[] { 7, 8 }, new[] { 3, 4, 0 }),
            (new[] { 1 }, new[] { 0, 3, 4 })
        };
        foreach (var (targetLevels, targets) in fallback)
        {
            foreach (var level in targetLevels)
            {
                if (!levels.Contains(level))
                {
                    continue;
                }

                foreach (var target in targets)
                {
                    if (!used[target])
                    {
                        map[level] = target;
                        used[target] = true;
                        break;
                    }
                }
            }
        }

        return map;
    }

    // 复刻 MaiUtils.ParseLevelStr 的定数解析（去掉 “+”/“?” 等后缀，取前导数字）。
    private static void ParseLevel(string? input, out int level, out int decimalPart)
    {
        level = 0;
        decimalPart = 0;
        if (string.IsNullOrWhiteSpace(input))
        {
            return;
        }

        var text = input.Trim();
        if (text.Length > 0 && !char.IsDigit(text[0]))
        {
            text = text[1..];
        }

        text = text.Replace('＋', '+').Replace("+", ".7");

        var match = System.Text.RegularExpressions.Regex.Match(text, @"^\d+(\.\d+)?");
        if (!match.Success)
        {
            return;
        }

        if (float.TryParse(match.Value, System.Globalization.CultureInfo.InvariantCulture, out var value))
        {
            level = (int)Math.Floor(value);
            decimalPart = (int)Math.Floor(value * 10 % 10);
        }
    }

    // 复刻 MaiUtils.GetLevelId（把 level*10 映射到游戏 musicLevelID）。
    private static int GetLevelId(int levelX10)
    {
        if (levelX10 >= 106)
        {
            if (levelX10 >= 126)
            {
                if (levelX10 >= 146)
                {
                    if (levelX10 < 156) return levelX10 >= 150 ? 23 : 22;
                    return 24;
                }

                if (levelX10 >= 136) return levelX10 >= 140 ? 21 : 20;
                return levelX10 >= 130 ? 19 : 18;
            }

            if (levelX10 >= 116) return levelX10 >= 120 ? 17 : 16;
            return levelX10 >= 110 ? 15 : 14;
        }

        if (levelX10 >= 86)
        {
            if (levelX10 >= 96) return levelX10 >= 100 ? 13 : 12;
            return levelX10 >= 90 ? 11 : 10;
        }

        if (levelX10 >= 76) return levelX10 >= 80 ? 9 : 8;
        return levelX10 >= 0 ? levelX10 / 10 : 0;
    }
}
