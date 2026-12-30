// Copyright (c) Richasy. All rights reserved.

using System.Collections.Frozen;

namespace Richasy.CalligraphyCatelog.Core.Harvesting;

/// <summary>
/// Deterministic calligraphy metadata classifier for inferring script style, dynasty, rubbing polarity,
/// and filtering out non-calligraphy photography/portraits during Wikimedia category discovery.
/// </summary>
internal static class CalligraphyMetadataClassifier
{
    private static readonly FrozenDictionary<string, string> MasterAliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["Wang Xizhi"] = "王羲之",
        ["Yan Zhenqing"] = "颜真卿",
        ["Ouyang Xun"] = "欧阳询",
        ["Chu Suiliang"] = "褚遂良",
        ["Liu Gongquan"] = "柳公权",
        ["Huaisu"] = "怀素",
        ["Huai Su"] = "怀素",
        ["Sun Guoting"] = "孙过庭",
        ["Zhang Xu"] = "张旭",
        ["Su Shi"] = "苏轼",
        ["Mi Fu"] = "米芾",
        ["Huang Tingjian"] = "黄庭坚",
        ["Cai Xiang"] = "蔡襄",
        ["Song Lizong"] = "宋理宗",
        ["Zhao Mengfu"] = "赵孟頫",
        ["Wen Zhengming"] = "文徵明",
        ["Dong Qichang"] = "董其昌",
        ["Zhu Yunming"] = "祝允明",
        ["Tang Yin"] = "唐寅",
        ["Wang Duo"] = "王铎",
        ["Bada Shanren"] = "八大山人",
        ["Zheng Xie"] = "郑燮",
        ["Fu Shan"] = "傅山",
        ["Wu Changshuo"] = "吴昌硕",
        ["Liang Qichao"] = "梁启超",
        ["Yueshan Daozong"] = "月山道宗",
    }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    private static readonly string[] PartialOrFragmentKeywords =
    [
        "detail", "局部", "特写", "特寫", "包首", "签条", "簽條", "题签", "題簽",
        "仕女图", "仕女圖", "杜堇画", "杜堇畫", "仇英", "画古贤", "畫古賢",
        "sec01", "sec02", "sec03", "sec04", "sec05", "sec06",
        "hand scroll-",
    ];

    private static readonly string[] NonCalligraphyKeywords =
    [
        "portrait", "statue", "tomb", "grave", "temple", "shrine", "memorial",
        "building", "museum", "exhibition", "exterior", "interior", "street",
        "road", "bridge", "garden", "park", "mountain", "river", "map",
        "logo", "icon", "flag", "coin", "stamp", "postage", "photograph",
        "bust", "sculpture", "stele pavilion", "bronze", "ceramic", "vase",
        "bowl", "jade", "bamboo and", "landscape", "birds and flowers",
        "flower", "orchid", "plum blossom painting", "peony", "chrysanthemum",
        "lotus", "rock and", "pine tree", "crane", "horse", "figure",
        "像", "肖像", "塑像", "雕塑", "雕像", "墓", "祠", "庙", "纪念馆", "故居",
        "公园", "风景", "合影", "照片", "邮票", "印章", "闲章", "款印", "竹石", "山水", "花鸟", "梅兰",
    ];

    private static readonly string[] PositiveCalligraphySignals =
    [
        "calligraphy", "script", "kaishu", "xingshu", "caoshu", "lishu", "zhuanshu",
        "rubbing", "stele", "inscription", "poem", "letter", "sutra", "preface",
        "handscroll", "scroll", "album", "couplet", "running", "cursive", "regular",
        "书", "書", "帖", "碑", "铭", "銘", "卷", "轴", "軸", "册", "冊",
        "尺牍", "尺牘", "书翰", "書翰", "千字文", "兰亭", "蘭亭", "经", "經",
        "赋", "賦", "序", "赞", "贊", "记", "記", "诗", "詩", "楷", "行", "草", "隶", "隸", "篆", "拓", "墨迹", "墨跡",
    ];

    public static string NormalizeMasterName(string name)
    {
        var trimmed = name.Trim();
        return MasterAliases.TryGetValue(trimmed, out var canonical) ? canonical : trimmed;
    }

    public static bool IsLikelyCalligraphyFile(string fileTitle, string? description, bool categoryIsStrictlyCalligraphy)
    {
        // Reject partial details, scroll wrappers, misclassified paintings, and isolated scroll fragments unconditionally.
        foreach (var fragment in PartialOrFragmentKeywords)
        {
            if (fileTitle.Contains(fragment, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        var combined = $"{fileTitle} {description}";

        // Reject portraits, monuments, landscapes, and non-calligraphy photos even inside artist categories.
        foreach (var bad in NonCalligraphyKeywords)
        {
            if (combined.Contains(bad, StringComparison.OrdinalIgnoreCase))
            {
                // Allow if filename explicitly marks it as calligraphy/inscription/rubbing (e.g., "Poem on Bamboo Calligraphy").
                if (fileTitle.Contains("calligraphy", StringComparison.OrdinalIgnoreCase)
                    || fileTitle.Contains("rubbing", StringComparison.OrdinalIgnoreCase)
                    || fileTitle.Contains('帖')
                    || fileTitle.Contains('書')
                    || fileTitle.Contains('书')
                    || fileTitle.Contains('碑'))
                {
                    continue;
                }

                return false;
            }
        }

        if (categoryIsStrictlyCalligraphy)
        {
            return true;
        }

        foreach (var positive in PositiveCalligraphySignals)
        {
            if (combined.Contains(positive, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public static string InferScript(string? title, string? description, string? fallback)
    {
        var text = $"{title} {description}";
        if (text.Contains("小楷", StringComparison.Ordinal) || text.Contains("small regular", StringComparison.OrdinalIgnoreCase))
        {
            return "小楷";
        }

        if (text.Contains("行楷", StringComparison.Ordinal) || text.Contains("xingkai", StringComparison.OrdinalIgnoreCase) || text.Contains("running-standard", StringComparison.OrdinalIgnoreCase))
        {
            return "行楷";
        }

        if (text.Contains("行草", StringComparison.Ordinal) || text.Contains("xingcao", StringComparison.OrdinalIgnoreCase) || text.Contains("semi-cursive", StringComparison.OrdinalIgnoreCase))
        {
            return "行草";
        }

        if (text.Contains("狂草", StringComparison.Ordinal) || text.Contains("草书", StringComparison.Ordinal) || text.Contains("草書", StringComparison.Ordinal) || text.Contains("cursive", StringComparison.OrdinalIgnoreCase) || text.Contains("caoshu", StringComparison.OrdinalIgnoreCase))
        {
            return "草书";
        }

        if (text.Contains("行书", StringComparison.Ordinal) || text.Contains("行書", StringComparison.Ordinal) || text.Contains("running script", StringComparison.OrdinalIgnoreCase) || text.Contains("xingshu", StringComparison.OrdinalIgnoreCase))
        {
            return "行书";
        }

        if (text.Contains("隶书", StringComparison.Ordinal) || text.Contains("隸書", StringComparison.Ordinal) || text.Contains("clerical", StringComparison.OrdinalIgnoreCase) || text.Contains("lishu", StringComparison.OrdinalIgnoreCase))
        {
            return "隶书";
        }

        if (text.Contains("篆书", StringComparison.Ordinal) || text.Contains("篆書", StringComparison.Ordinal) || text.Contains("石鼓", StringComparison.Ordinal) || text.Contains("seal script", StringComparison.OrdinalIgnoreCase) || text.Contains("zhuanshu", StringComparison.OrdinalIgnoreCase))
        {
            return "篆书";
        }

        if (text.Contains("楷书", StringComparison.Ordinal) || text.Contains("楷書", StringComparison.Ordinal) || text.Contains("正书", StringComparison.Ordinal) || text.Contains("regular script", StringComparison.OrdinalIgnoreCase) || text.Contains("standard script", StringComparison.OrdinalIgnoreCase) || text.Contains("kaishu", StringComparison.OrdinalIgnoreCase))
        {
            return "楷书";
        }

        return string.IsNullOrWhiteSpace(fallback) ? "行书" : fallback.Trim();
    }

    public static bool IsRubbing(string? title, string? medium, string? description)
    {
        var text = $"{title} {medium} {description}";
        return text.Contains("rubbing", StringComparison.OrdinalIgnoreCase)
            || text.Contains('拓')
            || text.Contains('碑');
    }

    public static string? InferDynasty(string? creatorText, string? dateText)
    {
        var text = $"{creatorText} {dateText}";
        if (text.Contains("Jin", StringComparison.OrdinalIgnoreCase) || text.Contains('晋') || text.Contains('晉'))
        {
            return "东晋";
        }

        if (text.Contains("Tang", StringComparison.OrdinalIgnoreCase) || text.Contains('唐'))
        {
            return "唐";
        }

        if (text.Contains("Northern Song", StringComparison.OrdinalIgnoreCase) || text.Contains("北宋", StringComparison.Ordinal))
        {
            return "北宋";
        }

        if (text.Contains("Southern Song", StringComparison.OrdinalIgnoreCase) || text.Contains("南宋", StringComparison.Ordinal))
        {
            return "南宋";
        }

        if (text.Contains("Song", StringComparison.OrdinalIgnoreCase) || text.Contains('宋'))
        {
            return "宋";
        }

        if (text.Contains("Yuan", StringComparison.OrdinalIgnoreCase) || text.Contains('元'))
        {
            return "元";
        }

        if (text.Contains("Ming", StringComparison.OrdinalIgnoreCase) || text.Contains('明'))
        {
            return "明";
        }

        if (text.Contains("Qing", StringComparison.OrdinalIgnoreCase) || text.Contains('清'))
        {
            return "清";
        }

        if (text.Contains("Republic", StringComparison.OrdinalIgnoreCase) || text.Contains("民国", StringComparison.Ordinal) || text.Contains("191", StringComparison.Ordinal) || text.Contains("192", StringComparison.Ordinal))
        {
            return "近现代";
        }

        // Fall back to numeric year inference if present.
        if (!string.IsNullOrWhiteSpace(dateText))
        {
            for (var i = 0; i <= dateText.Length - 4; i++)
            {
                if (char.IsAsciiDigit(dateText[i])
                    && char.IsAsciiDigit(dateText[i + 1])
                    && char.IsAsciiDigit(dateText[i + 2])
                    && char.IsAsciiDigit(dateText[i + 3])
                    && int.TryParse(dateText.AsSpan(i, 4), out var year))
                {
                    if (year is >= 265 and <= 420) return "东晋";
                    if (year is >= 618 and <= 907) return "唐";
                    if (year is >= 960 and <= 1127) return "北宋";
                    if (year is >= 1128 and <= 1279) return "南宋";
                    if (year is >= 1271 and <= 1368) return "元";
                    if (year is >= 1368 and <= 1644) return "明";
                    if (year is >= 1644 and <= 1911) return "清";
                    if (year > 1911) return "近现代";
                }
            }
        }

        return null;
    }

    public static string CleanWikimediaDisplayTitle(string fileTitle, string? author)
    {
        var name = fileTitle.Trim();
        if (name.StartsWith("File:", StringComparison.OrdinalIgnoreCase))
        {
            name = name[5..];
        }

        var dot = name.LastIndexOf('.');
        if (dot > 0 && name.Length - dot <= 5)
        {
            name = name[..dot];
        }

        name = name.Replace('_', ' ').Trim();
        foreach (var suffix in new[] { " - Google Art Project", " - Google Cultural Institute", " - National Palace Museum" })
        {
            if (name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                name = name[..^suffix.Length].Trim();
            }
        }

        if (!string.IsNullOrWhiteSpace(author)
            && !name.Contains(author, StringComparison.OrdinalIgnoreCase))
        {
            return $"{author} · {name}";
        }

        return name;
    }
}
