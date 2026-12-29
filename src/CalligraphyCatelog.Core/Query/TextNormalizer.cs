// Copyright (c) Richasy. All rights reserved.

using System.Collections.Frozen;

namespace Richasy.CalligraphyCatelog.Core.Query;

/// <summary>
/// Fast allocation-conscious text normalization and tokenization supporting simplified/traditional
/// Chinese calligraphy equivalences plus ASCII word/prefix matching.
/// </summary>
public static class TextNormalizer
{
    private static readonly FrozenDictionary<char, char> TraditionalToSimplified = new Dictionary<char, char>
    {
        ['趙'] = '赵', ['書'] = '书', ['經'] = '经', ['蘭'] = '兰', ['顏'] = '颜',
        ['眞'] = '真', ['懷'] = '怀', ['敘'] = '叙', ['蘇'] = '苏', ['軾'] = '轼',
        ['詩'] = '诗', ['黃'] = '黄', ['姪'] = '侄', ['時'] = '时', ['萬'] = '万',
        ['無'] = '无', ['觀'] = '观', ['歸'] = '归', ['靜'] = '静', ['龍'] = '龙',
        ['鳳'] = '凤', ['體'] = '体', ['隸'] = '隶', ['漢'] = '汉', ['晉'] = '晋',
        ['齊'] = '齐', ['陳'] = '陈', ['遼'] = '辽', ['國'] = '国', ['臺'] = '台',
        ['館'] = '馆', ['圖'] = '图', ['廣'] = '广', ['東'] = '东', ['鄭'] = '郑',
        ['歐'] = '欧', ['陽'] = '阳', ['詢'] = '询', ['孫'] = '孙', ['過'] = '过',
        ['張'] = '张', ['堅'] = '坚', ['徵'] = '征', ['鐸'] = '铎', ['鄧'] = '邓',
        ['賦'] = '赋', ['聖'] = '圣', ['記'] = '记', ['銘'] = '铭', ['軸'] = '轴',
        ['冊'] = '册', ['跡'] = '迹', ['紙'] = '纸', ['絹'] = '绢', ['畫'] = '画',
        ['傳'] = '传', ['學'] = '学', ['華'] = '华', ['宮'] = '宫', ['寶'] = '宝',
        ['禮'] = '礼', ['贊'] = '赞', ['寬'] = '宽', ['獻'] = '献', ['釋'] = '释',
        ['門'] = '门', ['開'] = '开', ['雲'] = '云', ['風'] = '风', ['飛'] = '飞',
        ['鳥'] = '鸟', ['馬'] = '马', ['魚'] = '鱼', ['鶴'] = '鹤', ['會'] = '会',
        ['陰'] = '阴', ['長'] = '长', ['樂'] = '乐', ['慶'] = '庆', ['歷'] = '历',
        ['歲'] = '岁', ['筆'] = '笔', ['硯'] = '砚', ['臨'] = '临', ['寫'] = '写',
        ['讀'] = '读', ['詞'] = '词', ['論'] = '论', ['說'] = '说', ['語'] = '语',
        ['題'] = '题', ['錄'] = '录', ['選'] = '选', ['叢'] = '丛', ['韻'] = '韵',
        ['聲'] = '声', ['義'] = '义', ['氣'] = '气', ['靈'] = '灵', ['愛'] = '爱',
        ['遠'] = '远', ['遊'] = '游', ['進'] = '进', ['運'] = '运', ['還'] = '还',
        ['邊'] = '边', ['達'] = '达', ['適'] = '适', ['遷'] = '迁', ['遺'] = '遗',
        ['穀'] = '谷', ['燦'] = '灿', ['廬'] = '庐', ['嶽'] = '岳', ['嶺'] = '岭',
        ['島'] = '岛', ['衛'] = '卫', ['軍'] = '军', ['將'] = '将', ['師'] = '师',
        ['帥'] = '帅', ['節'] = '节', ['範'] = '范', ['葉'] = '叶', ['蓮'] = '莲',
        ['莊'] = '庄', ['藥'] = '药', ['見'] = '见', ['視'] = '视', ['覺'] = '觉',
        ['覽'] = '览', ['親'] = '亲', ['貝'] = '贝', ['貢'] = '贡', ['財'] = '财',
        ['賢'] = '贤', ['賞'] = '赏', ['贈'] = '赠', ['車'] = '车', ['軒'] = '轩',
        ['載'] = '载', ['輝'] = '辉', ['輩'] = '辈', ['輪'] = '轮', ['輕'] = '轻',
        ['辭'] = '辞', ['辦'] = '办', ['農'] = '农', ['這'] = '这', ['連'] = '连',
        ['遲'] = '迟', ['鐘'] = '钟', ['鐵'] = '铁', ['鑒'] = '鉴', ['錦'] = '锦',
        ['鎮'] = '镇', ['問'] = '问', ['間'] = '间', ['閣'] = '阁', ['閱'] = '阅',
        ['關'] = '关', ['陸'] = '陆', ['隨'] = '随', ['隱'] = '隐', ['離'] = '离',
        ['難'] = '难', ['雙'] = '双', ['雜'] = '杂', ['電'] = '电', ['響'] = '响',
        ['頁'] = '页', ['項'] = '项', ['順'] = '顺', ['須'] = '须', ['頒'] = '颁',
        ['頓'] = '顿', ['領'] = '领', ['頗'] = '颇', ['頭'] = '头', ['類'] = '类',
        ['願'] = '愿', ['顧'] = '顾', ['顯'] = '显', ['飄'] = '飘', ['飲'] = '饮',
        ['飯'] = '饭', ['養'] = '养', ['餘'] = '余', ['馳'] = '驰', ['驅'] = '驱',
        ['驕'] = '骄', ['驗'] = '验', ['驚'] = '惊', ['魯'] = '鲁', ['鮮'] = '鲜',
        ['鳴'] = '鸣', ['鴻'] = '鸿', ['鵝'] = '鹅', ['點'] = '点', ['黨'] = '党',
        ['龜'] = '龟',
    }.ToFrozenDictionary();

    public static bool IsCjk(char ch)
        => (ch >= '\u4E00' && ch <= '\u9FFF')
            || (ch >= '\u3400' && ch <= '\u4DBF')
            || (ch >= '\uF900' && ch <= '\uFAFF');

    public static string Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var trimmed = value.Trim();
        var buffer = new char[trimmed.Length];
        for (var i = 0; i < trimmed.Length; i++)
        {
            var ch = char.ToLowerInvariant(trimmed[i]);
            if (TraditionalToSimplified.TryGetValue(ch, out var simplified))
            {
                ch = simplified;
            }

            buffer[i] = ch;
        }

        return new string(buffer);
    }

    public static string NormalizeFacetKey(string? value)
        => Normalize(value);

    /// <summary>
    /// Extracts CJK unigrams, CJK bigrams, and ASCII words/prefixes for the lock-free inverted index.
    /// </summary>
    public static void ExtractIndexTokens(string? rawText, HashSet<string> unigramsAndPrefixes, HashSet<string> cjkBigrams)
    {
        var normalized = Normalize(rawText);
        if (normalized.Length == 0)
        {
            return;
        }

        var i = 0;
        while (i < normalized.Length)
        {
            var ch = normalized[i];
            if (IsCjk(ch))
            {
                var start = i;
                while (i < normalized.Length && IsCjk(normalized[i]))
                {
                    unigramsAndPrefixes.Add(normalized.Substring(i, 1));
                    if (i > start)
                    {
                        cjkBigrams.Add(normalized.Substring(i - 1, 2));
                    }

                    i++;
                }
            }
            else if (char.IsAsciiLetterOrDigit(ch))
            {
                var start = i;
                while (i < normalized.Length && char.IsAsciiLetterOrDigit(normalized[i]))
                {
                    i++;
                }

                var word = normalized[start..i];
                unigramsAndPrefixes.Add(word);

                // Prefix indexing up to 16 chars enables instant prefix queries (e.g., "zhao", "princ", "iiif").
                var maxPrefix = Math.Min(word.Length, 16);
                for (var len = 2; len < maxPrefix; len++)
                {
                    unigramsAndPrefixes.Add(word[..len]);
                }
            }
            else
            {
                i++;
            }
        }
    }

    /// <summary>
    /// Parses a user query into normalized search clauses used for inverted-index lookup and scoring.
    /// </summary>
    public static IReadOnlyList<string> ExtractQueryClauses(string normalizedQuery)
    {
        if (string.IsNullOrWhiteSpace(normalizedQuery))
        {
            return [];
        }

        var clauses = new List<string>(4);
        var i = 0;
        while (i < normalizedQuery.Length)
        {
            var ch = normalizedQuery[i];
            if (IsCjk(ch))
            {
                var start = i;
                while (i < normalizedQuery.Length && IsCjk(normalizedQuery[i]))
                {
                    i++;
                }

                clauses.Add(normalizedQuery[start..i]);
            }
            else if (char.IsAsciiLetterOrDigit(ch))
            {
                var start = i;
                while (i < normalizedQuery.Length && char.IsAsciiLetterOrDigit(normalizedQuery[i]))
                {
                    i++;
                }

                clauses.Add(normalizedQuery[start..i]);
            }
            else
            {
                i++;
            }
        }

        return clauses;
    }
}
