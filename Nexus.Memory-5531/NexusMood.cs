using System;
using System.Collections.Generic;
using System.Linq;

namespace Nexus.Memory;

public sealed class NexusMood
{
    public double Valence { get; set; }
    public double Arousal { get; set; }
    public string Label { get; set; } = "平静";
    public int Matches { get; set; }
    public bool Strong => Arousal >= 0.6 || Math.Abs(Valence) >= 0.45;

    public static double Polarity(string? label) => label switch
    {
        "兴奋" or "开心" => 1,
        "生气" or "烦躁" or "焦虑" or "低落" or "疲惫" => -1,
        _ => 0
    };

    public string Text => $"{Label}（{Valence:+0.0;-0.0;0.0}）";
}

/// <summary>本地情绪词典：只读用户消息，零 token。用于门控回忆与「提不提」判断，不写入事实。</summary>
public static class NexusMoodReader
{
    static readonly Dictionary<string, double> Positive = new(StringComparer.Ordinal)
    {
        ["开心"] = 0.8, ["高兴"] = 0.7, ["喜欢"] = 0.6, ["爱"] = 0.6, ["太好了"] = 0.8,
        ["谢谢"] = 0.5, ["幸福"] = 0.8, ["满足"] = 0.6, ["期待"] = 0.6, ["兴奋"] = 0.8,
        ["棒"] = 0.6, ["赞"] = 0.5, ["舒服"] = 0.6, ["轻松"] = 0.5, ["暖"] = 0.5,
        ["感动"] = 0.6, ["笑了"] = 0.5, ["哈哈"] = 0.5, ["好玩"] = 0.5, ["不错"] = 0.4,
        ["顺利"] = 0.5, ["惊喜"] = 0.7, ["安心"] = 0.5, ["可爱"] = 0.5
    };

    static readonly Dictionary<string, double> NegativeLow = new(StringComparer.Ordinal)
    {
        ["难过"] = 0.8, ["伤心"] = 0.8, ["失落"] = 0.7, ["孤独"] = 0.7, ["委屈"] = 0.7,
        ["想哭"] = 0.8, ["哭了"] = 0.7, ["郁闷"] = 0.6, ["低落"] = 0.7, ["没意思"] = 0.5,
        ["无聊"] = 0.4, ["遗憾"] = 0.5, ["舍不得"] = 0.6, ["心累"] = 0.7, ["疲惫"] = 0.6,
        ["累"] = 0.5, ["困"] = 0.4, ["烦"] = 0.6, ["emo"] = 0.6, ["呜呜"] = 0.5
    };

    static readonly Dictionary<string, double> NegativeHigh = new(StringComparer.Ordinal)
    {
        ["生气"] = 0.8, ["气死"] = 0.9, ["火大"] = 0.8, ["恼火"] = 0.8, ["讨厌"] = 0.7,
        ["讨厌极了"] = 0.9, ["崩溃"] = 0.9, ["难受"] = 0.7, ["痛苦"] = 0.8, ["焦虑"] = 0.8,
        ["紧张"] = 0.7, ["害怕"] = 0.8, ["慌"] = 0.7, ["急死"] = 0.8, ["受不了"] = 0.8,
        ["烦死"] = 0.9, ["气人"] = 0.7, ["恶心"] = 0.7, ["救命"] = 0.8
    };

    static readonly string[] Intensifiers = { "很", "太", "特别", "非常", "超级", "真", "好", "极其", "超" };
    static readonly string[] Negations = { "不", "没", "无", "不是", "并不" };

    public static NexusMood Detect(string? text)
    {
        var mood = new NexusMood();
        if (string.IsNullOrWhiteSpace(text)) return mood;
        text = text.Trim();
        double valence = 0;
        double arousal = 0;
        int matches = 0;

        foreach ((string word, double weight) in Positive)
        {
            int at = text.IndexOf(word, StringComparison.OrdinalIgnoreCase);
            if (at < 0) continue;
            matches++;
            bool negated = Negated(text, at);
            double boost = Intensified(text, at) ? 1.5 : 1.0;
            if (negated) { valence -= weight * 0.6 * boost; arousal += 0.1; }
            else { valence += weight * boost; arousal += 0.2 * boost; }
        }
        foreach ((string word, double weight) in NegativeLow)
        {
            int at = text.IndexOf(word, StringComparison.OrdinalIgnoreCase);
            if (at < 0) continue;
            matches++;
            bool negated = Negated(text, at);
            double boost = Intensified(text, at) ? 1.5 : 1.0;
            if (negated) valence += 0.25 * boost;
            else { valence -= weight * boost; arousal += 0.1; }
        }
        foreach ((string word, double weight) in NegativeHigh)
        {
            int at = text.IndexOf(word, StringComparison.OrdinalIgnoreCase);
            if (at < 0) continue;
            matches++;
            bool negated = Negated(text, at);
            double boost = Intensified(text, at) ? 1.6 : 1.0;
            if (negated) valence += 0.2;
            else { valence -= weight * boost; arousal += 0.45 * boost; }
        }

        int exclamations = text.Count(c => c == '!' || c == '！');
        if (exclamations > 0) arousal += Math.Min(0.3, exclamations * 0.12);
        if (text.Count(c => c == '?') >= 3) arousal += 0.1;

        mood.Matches = matches;
        mood.Valence = Math.Max(-1, Math.Min(1, valence));
        mood.Arousal = Math.Max(0, Math.Min(1, arousal));
        mood.Label = LabelOf(mood.Valence, mood.Arousal, text);
        return mood;
    }

    static bool Negated(string text, int at)
    {
        int start = Math.Max(0, at - 3);
        string before = text.Substring(start, at - start);
        return Negations.Any(n => before.EndsWith(n, StringComparison.Ordinal));
    }

    static bool Intensified(string text, int at)
    {
        int start = Math.Max(0, at - 3);
        string before = text.Substring(start, at - start);
        return Intensifiers.Any(w => before.Contains(w, StringComparison.Ordinal));
    }

    static string LabelOf(double valence, double arousal, string text)
    {
        if (valence >= 0.35) return arousal >= 0.55 ? "兴奋" : "开心";
        if (valence <= -0.35)
        {
            if (arousal >= 0.55)
                return text.Contains("焦虑", StringComparison.Ordinal) || text.Contains("害怕", StringComparison.Ordinal)
                    || text.Contains("紧张", StringComparison.Ordinal) || text.Contains("慌", StringComparison.Ordinal)
                    ? "焦虑" : "生气";
            return text.Contains("累", StringComparison.Ordinal) || text.Contains("困", StringComparison.Ordinal)
                || text.Contains("疲惫", StringComparison.Ordinal) ? "疲惫" : "低落";
        }
        if (arousal >= 0.55) return "紧张";
        return "平静";
    }
}
