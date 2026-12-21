using System.Collections.Generic;

namespace MuConvert.utils;

// net8 没有 .NET 9+ 的 string.EnumerateLines()/IList.Index()，这里补上等价实现。
internal static class Net8Compat
{
    public static IEnumerable<string> EnumerateLines(this string text)
    {
        if (text.Length == 0)
        {
            yield break;
        }

        var start = 0;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\n')
            {
                var end = i;
                if (end > start && text[end - 1] == '\r')
                {
                    end--;
                }

                yield return text.Substring(start, end - start);
                start = i + 1;
            }
        }

        if (start <= text.Length - 1)
        {
            var end = text.Length;
            if (end > start && text[end - 1] == '\r')
            {
                end--;
            }

            yield return text.Substring(start, end - start);
        }
    }

    public static bool IsWhiteSpace(this string text)
    {
        foreach (var c in text)
        {
            if (!char.IsWhiteSpace(c))
            {
                return false;
            }
        }

        return true;
    }

    public static IEnumerable<(int Index, T Item)> Index<T>(this IList<T> source)
    {
        for (var i = 0; i < source.Count; i++)
        {
            yield return (i, source[i]);
        }
    }
}
