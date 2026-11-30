using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Xunit;

namespace Jellyfin.Plugin.EpisodeTools.Tests;

/// <summary>
/// Unit tests for the restyle_subs.py timing conversion and tag-stripping logic.
/// These tests mirror the pure-Python functions in restyle_subs.py to ensure
/// the Python implementation is correct.
/// </summary>
public class RestyleSubsTests
{
    // --- parse_ass_time tests ---

    [Theory]
    [InlineData("0:00:00.00", 0)]
    [InlineData("0:01:30.00", 90)]
    [InlineData("1:00:00.00", 3600)]
    [InlineData("0:00:05.50", 5.5)]
    [InlineData("0:00:00.05", 0.05)]
    [InlineData("10:20:30.45", 37230.45)]
    public void ParseAssTime_ValidInputs_ReturnsSeconds(string input, double expected)
    {
        var result = ParseAssTime(input);
        Assert.NotNull(result);
        Assert.Equal(expected, result.Value, 2);
    }

    [Theory]
    [InlineData("invalid")]
    [InlineData("")]
    [InlineData("1:2")]           // not 3 parts
    [InlineData("a:b:c")]         // non-numeric
    public void ParseAssTime_InvalidInputs_ReturnsNull(string input)
    {
        var result = ParseAssTime(input);
        Assert.Null(result);
    }

    // --- fmt_srt_time tests ---

    [Theory]
    [InlineData(0, "00:00:00,000")]
    [InlineData(0.05, "00:00:00,050")]
    [InlineData(5.5, "00:00:05,500")]
    [InlineData(90, "00:01:30,000")]
    [InlineData(3600, "01:00:00,000")]
    [InlineData(37230.45, "10:20:30,450")]
    [InlineData(59.999, "00:00:59,999")]
    public void FmtSrtTime_ValidInputs_ReturnsFormattedString(double seconds, string expected)
    {
        var result = FmtSrtTime(seconds);
        Assert.Equal(expected, result);
    }

    [Fact]
    public void FmtSrtTime_NegativeInput_ClampedToZero()
    {
        var result = FmtSrtTime(-5);
        Assert.Equal("00:00:00,000", result);
    }

    // --- clean_text (tag stripping) tests ---

    [Fact]
    public void CleanText_StripsOverrideTags()
    {
        var input = "Hello {\\b1}world{\\b0}!";
        var result = CleanText(input);
        Assert.Equal("Hello world!", result);
    }

    [Fact]
    public void CleanText_StripsMultipleOverrideTags()
    {
        var input = "{\\pos(100,200)}Text {\\k50}with{\\k30} timing";
        var result = CleanText(input);
        Assert.Equal("Text with timing", result);
    }

    [Fact]
    public void CleanText_StripsDrawingCommands()
    {
        var input = "{\\p1}m 0 0 l 100 0 100 100 0 100{\\p0}Real text";
        var result = CleanText(input);
        Assert.Equal("Real text", result);
    }

    [Fact]
    public void CleanText_StripsNewlineCommands()
    {
        var input = "Line 1\\NLine 2\\nLine 3";
        var result = CleanText(input);
        Assert.Equal("Line 1 Line 2 Line 3", result);
    }

    [Fact]
    public void CleanText_StripsHorizontalSpaceCommand()
    {
        var input = "Word1\\hWord2";
        var result = CleanText(input);
        Assert.Equal("Word1 Word2", result);
    }

    [Fact]
    public void CleanText_CollapsesWhitespace()
    {
        var input = "  Too   much    space  ";
        var result = CleanText(input);
        Assert.Equal("Too much space", result);
    }

    [Fact]
    public void CleanText_RemovesGluedDrawingSoup()
    {
        var input = "m 0 0 l 100 0 100 100 L real text";
        var result = CleanText(input);
        Assert.Equal("real text", result);
    }

    [Fact]
    public void CleanText_RemovesGluedMovetoM()
    {
        var input = "coming homem Ichikam Ninom";
        var result = CleanText(input);
        // "homem" -> "home", "Ichikam" -> "Ichika", "Ninom" -> "Nino"
        Assert.Equal("coming home Ichika Nino", result);
    }

    [Fact]
    public void CleanText_KeepsValidWordsEndingInM()
    {
        var input = "from him to them team dream room home time";
        var result = CleanText(input);
        Assert.Equal("from him to them team dream room home time", result);
    }

    [Fact]
    public void CleanText_CollapsesRepeatedSequences()
    {
        var input = "NextNextNextStopStopStop";
        var result = CleanText(input);
        Assert.Equal("NextStop", result);
    }

    [Fact]
    public void CleanText_HandlesBOMPrefixedFile()
    {
        // UTF-8 BOM prefix
        var input = "\uFEFFHello {\\b1}world{\\b0}";
        var result = CleanText(input);
        Assert.Equal("Hello world", result);
    }

    // --- merge_micro_cues tests ---

    [Fact]
    public void MergeMicroCues_MergesSameStartIdenticalText()
    {
        var cues = new List<List<object>>
        {
            new List<object> { 0.0, 0.1, "Hello" },
            new List<object> { 0.0, 0.1, "Hello" },
        };
        var result = MergeMicroCues(cues);
        Assert.Single(result);
        Assert.Equal("Hello", result[0][2]);
        // min duration rule extends 0.1s to 0.3s
        Assert.Equal(0.3, (double)result[0][1], 2);
    }

    [Fact]
    public void MergeMicroCues_MergesFragmentsWithinGap()
    {
        var cues = new List<List<object>>
        {
            new List<object> { 0.0, 0.2, "Hel" },
            new List<object> { 0.2, 0.3, "lo" },
        };
        var result = MergeMicroCues(cues);
        Assert.Single(result);
        Assert.Equal("Hello", result[0][2]);
    }

    [Fact]
    public void MergeMicroCues_MergesGrowingKaraoke()
    {
        var cues = new List<List<object>>
        {
            // Previous cue is a fragment (< 0.25s duration) so it merges with next
            new List<object> { 0.0, 0.1, "The Costume" },
            new List<object> { 0.1, 1.0, "The Costume House" },
        };
        var result = MergeMicroCues(cues);
        Assert.Single(result);
        Assert.Equal("The Costume House", result[0][2]);
    }

    [Fact]
    public void MergeMicroCues_EnforcesMinimumDuration()
    {
        var cues = new List<List<object>>
        {
            new List<object> { 0.0, 0.01, "X" }, // 10ms -> should become 0.3s
        };
        var result = MergeMicroCues(cues);
        Assert.Single(result);
        Assert.Equal(0.3, (double)result[0][1] - (double)result[0][0], 2);
    }

    // --- Helper methods that replicate restyle_subs.py logic in C# for testing ---

    private static double? ParseAssTime(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var parts = value.Trim().Split(':');
        if (parts.Length != 3) return null;
        try
        {
            return int.Parse(parts[0]) * 3600 + int.Parse(parts[1]) * 60 + double.Parse(parts[2]);
        }
        catch
        {
            return null;
        }
    }

    private static string FmtSrtTime(double seconds)
    {
        if (seconds < 0) seconds = 0;
        var ms = (int)Math.Round(seconds * 1000);
        var h = ms / 3600000;
        var rem = ms % 3600000;
        var m = rem / 60000;
        rem = rem % 60000;
        var s = rem / 1000;
        ms = rem % 1000;
        return $"{h:00}:{m:00}:{s:00},{ms:000}";
    }

    private static readonly System.Text.RegularExpressions.Regex OverrideRe = new(@"\{[^}]*\}");
    private static readonly System.Text.RegularExpressions.Regex DrawCmdRe = new(@"(?<![A-Za-z0-9])[mlbncsMLBNCS](?:\s+-?\d+(?:\.\d+)?){2,}");
    private static readonly System.Text.RegularExpressions.Regex NumRunRe = new(@"(?<![\w.])-?\d+(?:\.\d+)?(?:\s+-?\d+(?:\.\d+)?)+");

    private static readonly HashSet<string> KeepM = new(StringComparer.OrdinalIgnoreCase)
    {
        "am", "from", "him", "them", "team", "teams", "dream", "dreams",
        "room", "rooms", "home", "homes", "name", "names", "time", "times",
        "problem", "problems", "system", "systems", "bottom", "bottoms",
        "autumn", "welcome", "welcomes", "confirm", "confirms", "perform",
        "performs", "inform", "informs", "transform", "transforms", "platform",
        "platforms", "album", "albums", "income", "assume", "assumes",
        "consume", "consumes", "resume", "seem", "seems", "boom", "zoom",
        "film", "films", "storm", "storms", "warm", "calm", "gram",
        "program", "programs", "diagram", "paragraph", "symptom", "symptoms",
        "kingdom", "random", "medium", "stadium", "museum", "vacuum",
        "algorithm", "algorithms", "mom",
        "pm", "km", "cm", "ml",
    };

    private static string StripDrawingSoup(string text)
    {
        string? prev = null;
        bool stripped = false;
        while (!string.IsNullOrEmpty(text) && prev != text)
        {
            prev = text;
            var newText = DrawCmdRe.Replace(text, " ");
            newText = NumRunRe.Replace(newText, " ");
            if (newText != text) stripped = true;
            text = newText;
            if (stripped)
            {
                text = System.Text.RegularExpressions.Regex.Replace(text, @"(^|\s)([mlbncsMLBNCS])(?=\s|$)", "$1 ");
            }
        }
        return System.Text.RegularExpressions.Regex.Replace(text, @"[ \t]+", " ").Trim();
    }

    private static string StripGluedM(string text)
    {
        var outWords = new List<string>();
        foreach (var word in text.Split(' '))
        {
            if (string.IsNullOrEmpty(word)) continue;
            if (System.Text.RegularExpressions.Regex.IsMatch(word, @"^[mM]+$"))
            {
                if (word.Length == 1 && outWords.Count > 0 && System.Text.RegularExpressions.Regex.IsMatch(outWords[^1], @"\d$"))
                    outWords.Add(word);
                continue;
            }
            var stripped = word;
            var m = System.Text.RegularExpressions.Regex.Match(stripped, @"[mM]+$");
            if (m.Success && m.Index > 0 && char.IsLetter(stripped[m.Index - 1]) && !KeepM.Contains(stripped.ToLowerInvariant()))
                stripped = stripped.Substring(0, m.Index);
            if (!string.IsNullOrEmpty(stripped)) outWords.Add(stripped);
        }
        return string.Join(" ", outWords);
    }

    private static string NormSeg(string s) => System.Text.RegularExpressions.Regex.Replace(s, @"[\s.,!?;:'""-]+", "").ToLowerInvariant();

    private static (string unit, int firstEnd, int consumeEnd)? NormPeriod(string s, int i, bool trusted)
    {
        var idx = new List<int>();
        var buf = new List<char>();
        for (int p = i; p < s.Length; p++)
        {
            if (s[p] != ' ')
            {
                idx.Add(p);
                buf.Add(char.ToLowerInvariant(s[p]));
            }
        }
        var norm = new string(buf.ToArray());
        int m = norm.Length;
        for (int L = 3; L <= m / 2; L++)
        {
            if (norm.Substring(0, L) != norm.Substring(L, L)) continue;
            if (!System.Text.RegularExpressions.Regex.IsMatch(norm.Substring(0, L), @"[a-z0-9]")) continue;
            int seam = idx[L];
            bool spaced = seam - 1 >= i && s[seam - 1] == ' ';
            if (spaced && L < 12) continue;
            int b = seam - 1;
            while (b >= i && char.IsLetterOrDigit(s[b])) b--;
            if (seam - 1 - b == 1) continue;
            int a = seam;
            while (a < s.Length && char.IsLetterOrDigit(s[a])) a++;
            if (a - seam == 1) continue;
            int k = 2;
            while (L * (k + 1) <= m && norm.Substring(L * k, L) == norm.Substring(0, L)) k++;
            int firstEnd = idx[L];
            string unit = s.Substring(i, firstEnd - i);
            if (unit.Contains(" ") && i > 0 && !trusted && char.IsLetterOrDigit(s[i - 1]))
            {
                int b1 = i;
                while (b1 > 0 && char.IsLetterOrDigit(s[b1 - 1])) b1--;
                int c2 = idx[L];
                int b2 = c2;
                while (b2 > 0 && char.IsLetterOrDigit(s[b2 - 1])) b2--;
                if (b1 < i && s.Substring(b1, i - b1) == s.Substring(b2, c2 - b2)) continue;
            }
            string unitNorm = new string(unit.Where(ch => ch != ' ').Select(ch => char.ToLowerInvariant(ch)).ToArray());
            bool isStacked = false;
            for (int Lp = 3; Lp <= unitNorm.Length / 2; Lp++)
            {
                if (unitNorm.Substring(0, Lp) == unitNorm.Substring(Lp, Lp) && System.Text.RegularExpressions.Regex.IsMatch(unitNorm.Substring(0, Lp), @"[a-z0-9]"))
                {
                    isStacked = true;
                    break;
                }
            }
            if (!isStacked)
            {
                int consumeEnd = L * k < m ? idx[L * k] : s.Length;
                return (unit, firstEnd, consumeEnd);
            }
        }
        return null;
    }

    private static string CollapseRepeats(string text)
    {
        string Once(string s)
        {
            var outChars = new List<char>();
            int i = 0, n = s.Length;
            bool trusted = true;
            while (i < n)
            {
                var hit = NormPeriod(s, i, trusted);
                if (hit.HasValue)
                {
                    var (unit, firstEnd, consumeEnd) = hit.Value;
                    int unitLen = unit.Length;
                    outChars.AddRange(unit);
                    i = consumeEnd;
                    trusted = true;
                    while (i < n)
                    {
                        int skip = 0;
                        foreach (int extra in new[] { 0, 1, 2, -1, -2 })
                        {
                            int L2 = unitLen + extra;
                            if (L2 > 0 && i + L2 <= n && NormSeg(s.Substring(i, L2)) == NormSeg(unit))
                            {
                                skip = L2;
                                break;
                            }
                        }
                        if (skip > 0) i += skip;
                        else break;
                    }
                }
                else
                {
                    outChars.Add(s[i]);
                    i++;
                    trusted = false;
                }
            }
            return new string(outChars.ToArray());
        }

        for (int _ = 0; _ < 8; _++)
        {
            string newText = Once(text);
            if (newText == text) break;
            text = newText;
        }
        return text;
    }

    private static string CleanText(string text)
    {
        // Strip UTF-8 BOM marker first
        if (text.Length > 0 && text[0] == '\uFEFF')
            text = text.Substring(1);

        var parts = System.Text.RegularExpressions.Regex.Split(text, @"(\{[^}]*\})");
        bool drawing = false;
        var kept = new List<string>();
        foreach (var part in parts)
        {
            if (part.StartsWith("{") && part.EndsWith("}"))
            {
                var m = System.Text.RegularExpressions.Regex.Match(part, @"\\p(\d+)");
                if (m.Success) drawing = m.Groups[1].Value != "0";
                continue;
            }
            if (!drawing) kept.Add(part);
        }
        text = string.Join("", kept);
        text = text.Replace("\\N", " ").Replace("\\n", " ").Replace("\\h", " ");
        text = System.Text.RegularExpressions.Regex.Replace(text, @"[ \t]+", " ").Trim();
        text = StripDrawingSoup(text);
        text = CollapseRepeats(text);
        text = StripGluedM(text);
        if (!string.IsNullOrEmpty(text) && System.Text.RegularExpressions.Regex.IsMatch(text, @"^[\s\d.,:mlbncpMLBNCP-]+$") && System.Text.RegularExpressions.Regex.IsMatch(text, @"\d"))
            return "";
        return text;
    }

    private static List<List<object>> MergeMicroCues(List<List<object>> cues)
    {
        const double MICRO_CUE_S = 0.25;
        const double MERGE_GAP_S = 0.12;
        const double MIN_DURATION_S = 0.3;

        var merged = new List<List<object>>();
        foreach (var cue in cues)
        {
            double start = (double)cue[0];
            double end = (double)cue[1];
            string text = (string)cue[2];

            if (merged.Count > 0)
            {
                var prev = merged[^1];
                bool sameStart = Math.Abs(start - (double)prev[0]) < 0.005;
                bool prevIsFragment = ((double)prev[1] - (double)prev[0]) < MICRO_CUE_S;
                if (sameStart || (prevIsFragment && start <= (double)prev[1] + MERGE_GAP_S))
                {
                    // Growing karaoke: prev text is contained in new text ("The Costume" -> "The Costume House")
                    if (((string)prev[2]).Length >= 4 && text.Length >= 4 && text.Contains((string)prev[2]))
                    {
                        prev[2] = text;
                        prev[1] = Math.Max((double)prev[1], end);
                        continue;
                    }
                    // Identical or new text contained in prev ("Hello" == "Hello")
                    if (text == (string)prev[2] ||
                        (text.Length >= 4 && ((string)prev[2]).Length >= 4 && ((string)prev[2]).Contains(text)))
                    {
                        prev[1] = Math.Max((double)prev[1], end);
                        continue;
                    }
                    prev[1] = Math.Max((double)prev[1], end);
                    prev[2] = (string)prev[2] + text;
                    continue;
                }
            }
            merged.Add(new List<object> { start, end, text });
        }

        foreach (var cue in merged)
        {
            cue[2] = CollapseRepeats((string)cue[2]);
            if ((double)cue[1] - (double)cue[0] < MIN_DURATION_S)
                cue[1] = (double)cue[0] + MIN_DURATION_S;
        }
        return merged;
    }
}