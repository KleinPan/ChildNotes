using System.Globalization;
using System.Text.RegularExpressions;
using ChildNotes.Shared.Constants;
using ChildNotes.Shared.Dtos;

namespace ChildNotes.Shared.Services;

/// <summary>
/// AI 智能记规则降级解析器：前后端共用。
/// 将自然语言文本解析为结构化育儿记录（基于正则和关键词匹配）。
/// 当 AI 不可用时，用此降级解析保证基本可用性。
/// </summary>
public static class AiNoteRuleParser
{
    // ===== 预编译正则（SourceGenerator 在 Shared 层不可用，用 static readonly）=====

    private static readonly Regex FeedAmountRegex =
        new(@"(\d+)(?:\s*多)?\s*(ml|毫升|mL|奶粉|母乳|奶)", RegexOptions.Compiled);

    /// <summary>
    /// 纯数字喂奶：用户省略单位（如"喝了110"、"吃了120"、"3点喝了90"）。
    /// 育儿语境下"喝/吃+数字"默认指奶量 ml。限 2-3 位（10-999）避免误匹配。
    /// 兼容"喝/吃 + 奶类词 + 数字"写法（如"吃奶120"、"喝了奶粉120"），
    /// 以及动词与数字间夹逗号的写法（如"吃奶，120"，逗号切分后回退整句解析时命中）。
    /// 否定前瞻排除紧跟其他单位词的情况（虽带单位的已由 FeedAmountRegex 先匹配，此处保险）。
    /// </summary>
    private static readonly Regex FeedBareAmountRegex =
        new(@"[喝吃][了]?\s*(?:奶粉|母乳|奶)?\s*[，,、]?\s*(\d{2,3})(?!\s*(?:ml|毫升|mL|克|g|个|勺|碗|包|粒|滴|片|丸|度|℃))", RegexOptions.Compiled);

    private static readonly Regex BreastRegex =
        new(@"(?:左|left)\s*(\d+)\s*(?:分|min|分钟)?.*?(?:右|right)\s*(\d+)\s*(?:分|min|分钟)?", RegexOptions.Compiled);

    private static readonly Regex SleepDurationRegex =
        new(@"(\d+)\s*(?:分|min|分钟)", RegexOptions.Compiled);

    private static readonly Regex TempRegex =
        new(@"(\d+(?:\.\d+)?)\s*(?:℃|度)", RegexOptions.Compiled);

    private static readonly Regex GrowthRegex =
        new(@"(?:身高|高)\s*(\d+(?:\.\d+)?)\s*(?:cm|厘米)?.*(?:体重|重)\s*(\d+(?:\.\d+)?)\s*(?:kg|公斤|斤)?", RegexOptions.Compiled);

    // 时间正则：支持阿拉伯数字（1-23）和中文数字（一/两/三.../十/十一.../二十三）。
    // 修复"凌晨一点"、"两点半"、"十点了"等中文数字时间无法识别导致落库为当前时间的 bug。
    private static readonly Regex TimeRegex =
        new(@"(\d{1,2}|[零一二两三四五六七八九十]|十[零一二三四五六七八九]|二十[零一二三四五六七八九]?)\s*(?:点|:|：)\s*(半|\d{1,2}|[零一二两三四五六七八九十])?", RegexOptions.Compiled);

    private static readonly Regex SleepRangeRegex =
        new(@"(\d{1,2}|[零一二两三四五六七八九十]|十[零一二三四五六七八九]|二十[零一二三四五六七八九]?)\s*(?:点|:|：)\s*(半|\d{0,2}|[零一二两三四五六七八九十]?)\s*睡到\s*(\d{1,2}|[零一二两三四五六七八九十]|十[零一二三四五六七八九]|二十[零一二三四五六七八九]?)\s*(?:点|:|：)\s*(半|\d{0,2}|[零一二两三四五六七八九十]?)", RegexOptions.Compiled);

    private static readonly Regex MlAmountRegex =
        new(@"(\d+)\s*(?:ml|毫升|mL)", RegexOptions.Compiled);

    // 绝对日期正则：支持 "11月28日/11月28号"（年份推断）与 "2026-11-28/2026/11/28"（带年份）。
    // 不支持不带年份的 "11/28"、"11-28"：易与分数（1/2片）、区间（1-2勺）混淆。
    private static readonly Regex AbsoluteMonthDayRegex =
        new(@"(?<!\d)(\d{1,2})\s*月\s*(\d{1,2})(?!\d)\s*[日号]?", RegexOptions.Compiled);

    private static readonly Regex AbsoluteFullDateRegex =
        new(@"(?<!\d)(\d{4})\s*[/-]\s*(\d{1,2})\s*[/-]\s*(\d{1,2})(?!\d)", RegexOptions.Compiled);

    // ===== 辅食关键词/单位 =====

    private static readonly string[] CompFoodKeywords = { "泥", "粥", "稀饭", "米粉", "面条", "辅食", "蛋黄", "肉泥", "果泥", "肝粉", "核桃油", "油", "香蕉", "苹果", "梨", "南瓜", "红薯", "土豆", "胡萝卜", "西兰花", "猪肉", "牛肉", "鸡肉", "鱼肉", "虾", "蛋黄", "蛋白", "鸡蛋", "蛋羹", "羹", "米饭", "馒头", "包子", "饺子", "馄饨", "汤", "糊", "糕", "饼", "菠菜", "猪肝" };

    /// <summary>判断文本是否含辅食关键词。</summary>
    private static bool ContainsComplementaryFood(string text)
        => CompFoodKeywords.Any(text.Contains);

    /// <summary>
    /// 判断文本是否含其他事件关键词（奶/睡/尿/便/体温/体重/药/水/洗澡等）。
    /// 用于辅食多食材场景预判断：若同时含其他事件，则不能简单按辅食整句处理。
    /// </summary>
    private static bool ContainsOtherEventKeyword(string text)
    {
        var otherKeywords = new[]
        {
            "奶", "睡", "尿", "便", "屎", "体温", "烧", "咳嗽", "吐",
            "药", "水", "洗澡", "洗", "量", "秤", "重", "高",
            "AD", "ad", "维", "益生菌", "DHA", "钙", "铁", "锌",
            "亲喂", "瓶喂", "泵", "吸", "游戏", "玩",
        };
        return otherKeywords.Any(text.Contains);
    }

    // ===== 异常关键词 =====

    private static readonly string[] AbnKeywords = { "发烧", "发热", "咳嗽", "呕吐", "吐奶", "腹泻", "拉肚子", "异常", "不舒服", "感冒", "鼻塞", "流涕" };

    #region 多条解析

    /// <summary>
    /// 判断文本是否应直接跳过规则快速路径、强制走 AI 解析。
    /// 启发式：长文本或多逗号场景往往包含描述性语句/感慨尾句/复合语义，规则无法准确剥离，应交由 AI。
    /// - 长度 &gt; 15 字（去掉首段时间数字后的有效文本长度）
    /// - 或逗号数 &gt;= 3（多段并列，可能含描述性尾句）
    /// 仅用于决定是否跳过规则快速路径，规则解析仍会作为 AI 失败的兜底执行。
    /// </summary>
    public static bool ShouldForceAi(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;

        // 结构化复合句识别：含 ≥2 个时间点 + 事件关键词（吃/喝/睡/换/拉等）。
        // 这种文本是"时间+事件"的并列结构，NoteSplitter 能按逗号切分后逐段解析，
        // 不属于"大段描述性话"，不应强制 AI。
        var timeMatches = TimeRegex.Matches(text);
        if (timeMatches.Count >= 2)
        {
            var hasEventKw = text.Contains("吃") || text.Contains("喝") || text.Contains("睡")
                || text.Contains("换") || text.Contains("拉") || text.Contains("尿")
                || text.Contains("便") || text.Contains("量") || text.Contains("体温")
                || text.Contains("洗澡") || text.Contains("药");
            if (hasEventKw) return false;
        }

        // 去掉首段时间数字（如"17点20"）后的有效文本长度
        var stripped = TimeRegex.Replace(text, "");
        if (stripped.Length > 15) return true;
        // 逗号数（中英文都算）
        int commaCount = 0;
        foreach (var c in text)
            if (c == '，' || c == ',') commaCount++;
        return commaCount >= 3;
    }

    /// <summary>
    /// 多条解析：先用 NoteSplitter 切分复合语句，再逐段解析。
    /// 若切分后所有段都解析失败，回退到对原句调一次 Parse，避免切分破坏整体语义。
    /// </summary>
    public static List<AiNoteParseItem> ParseMulti(string text, DateTime? now = null)
    {
        // 辅食多食材场景预判断：含辅食关键词 + 含逗号 + 不含其他事件关键词（奶/睡/尿/便/体温/药等）
        // 此时逗号分隔的是食材列表而非多件事，不切分，直接整句解析成 1 条 complementary
        if (ContainsComplementaryFood(text) && text.Contains('，') && !ContainsOtherEventKeyword(text))
        {
            var compItem = Parse(text, now);
            if (compItem.RecordType == RecordType.Complementary)
                return new List<AiNoteParseItem> { compItem };
        }

        var segments = NoteSplitter.Split(text);
        if (segments.Count == 0)
            return new List<AiNoteParseItem> { Parse(text, now) };

        // 合并"喂奶动词段 + 紧随其后的纯奶量段"（如"19:30吃奶，120"），
        // 否则奶量被逗号切到独立段：既丢失时间，无单位时也无法识别为 feed。
        segments = MergeMilkAmountSegments(segments);

        var results = new List<AiNoteParseItem>(segments.Count);
        // 追踪前一段睡眠的 EndTime，用于"睡到X点，喝了奶"模式的时间继承：
        // 后续 Feed/Water/Supplement 段若无显式时间，则用睡眠结束时间作为记录时间
        // （语义上：醒来后喝奶/喝水/吃补剂的时间 ≈ 睡眠结束时间）
        string? inheritedTime = null;
        // 追踪前一段的 Time（所有类型），用于"同时"连接词的时间继承：
        // "然后吃了145奶，同时大便一次"——大便与喂奶同时，继承喂奶时间
        string? lastTime = null;
        foreach (var seg in segments)
        {
            var item = Parse(seg, now);
            // 兜底未识别（activity + 原文）的段不加入结果，避免噪声
            // 但如果整句只有一段且未识别，仍需返回兜底
            if (item.RecordType == RecordType.Activity && item.Confidence <= 0.2 && segments.Count > 1)
                continue;

            // 时间继承1：睡眠后醒来动作（Feed/Water/Supplement）无显式时间时用睡眠 EndTime
            // 优先级高于"同时"继承（更具体的语义场景）
            if (inheritedTime is not null
                && item.Time is null
                && (item.RecordType == RecordType.Feed
                    || item.RecordType == RecordType.Water
                    || item.RecordType == RecordType.Supplement))
            {
                item.Time = inheritedTime;
            }

            // 时间继承2："同时"连接词表示与前一段同时发生，继承前一段时间
            // 适用场景：尿布/体温/生长等不睡眠的段，与喂奶/辅食等同时发生
            if (item.Time is null && lastTime is not null && seg.Contains("同时"))
            {
                item.Time = lastTime;
            }

            results.Add(item);

            // 更新 lastTime：所有类型段，有 Time 就追踪（供下一段"同时"继承）
            if (item.Time is not null)
                lastTime = item.Time;

            // 更新 inheritedTime：睡眠段有 EndTime 时记录，其他段清空（避免跨事件链式继承）
            if (item.RecordType == RecordType.Sleep && !string.IsNullOrEmpty(item.EndTime))
                inheritedTime = item.EndTime;
            else
                inheritedTime = null;

            // 复合句后处理：若当前段解析出 feed，但原段同时含明确的 water 表述
            // （如"喝了110奶粉和10ml水"），补充一条 water 记录，避免丢失。
            // NoteSplitter 不切分"和"字（太通用易误伤），故在此针对性补解。
            if (item.RecordType == RecordType.Feed && ContainsWaterAmount(seg))
            {
                var waterItem = ParseWater(seg);
                // 仅在 water 提取出水量时才补充（避免无意义的重复记录）
                if (waterItem.Amount.HasValue)
                {
                    // 补充的 water 也继承时间（与 feed 同时间段）
                    if (item.Time is not null && waterItem.Time is null)
                        waterItem.Time = item.Time;
                    results.Add(waterItem);
                }
            }
        }
        // 若全部段都被跳过（罕见），回退到原句解析
        if (results.Count == 0)
            results.Add(Parse(text, now));
        return results;
    }

    /// <summary>
    /// 合并"喂奶动词段 + 紧随其后的纯奶量段"。
    /// NoteSplitter 会按逗号切分，"19:30吃奶，120" 被切成两段后，奶量段既丢失时间，
    /// 无单位时也无法识别为 feed。仅在前一段含"吃/喝"且以奶类词结尾、
    /// 后一段恰为 2~3 位纯数字（可带 ml/毫升）时合并，避免误伤其他场景。
    /// </summary>
    private static List<string> MergeMilkAmountSegments(List<string> segments)
    {
        if (segments.Count < 2) return segments;

        var merged = new List<string>(segments.Count);
        foreach (var seg in segments)
        {
            if (merged.Count > 0
                && IsBareMilkAmountSegment(seg)
                && IsMilkVerbEndingSegment(merged[^1]))
            {
                merged[^1] += seg;
            }
            else
            {
                merged.Add(seg);
            }
        }
        return merged;
    }

    /// <summary>判断是否为纯奶量段（2~3 位数字，可带 ml/毫升 单位）。</summary>
    private static bool IsBareMilkAmountSegment(string seg)
        => Regex.IsMatch(seg, @"^\d{2,3}\s*(?:ml|毫升|mL)?$");

    /// <summary>判断是否为以奶类词结尾的喂奶动词段（如"19:30吃奶"、"喝了奶粉"）。</summary>
    private static bool IsMilkVerbEndingSegment(string seg)
    {
        var s = seg.TrimEnd();
        if (!s.Contains('吃') && !s.Contains('喝'))
            return false;
        return s.EndsWith("奶") || s.EndsWith("奶粉") || s.EndsWith("母乳");
    }

    /// <summary>
    /// 判断文本是否含明确的"水量"表述（X ml/毫升 水）。
    /// 用于复合句后处理：feed 段同时含水量时需补充 water 记录。
    /// </summary>
    private static bool ContainsWaterAmount(string text)
    {
        if (!text.Contains("水"))
            return false;
        return MlAmountRegex.Match(text).Success;
    }

    #endregion

    #region 单条规则解析主逻辑

    /// <summary>
    /// 单条解析：覆盖最常见的育儿记录表述。
    /// 判定优先级：water → supplement → feed(瓶喂) → feed(亲喂) → diaper → sleep → temperature → growth → complementary → pump → abnormal → 兜底 activity。
    /// </summary>
    public static AiNoteParseItem Parse(string text, DateTime? now = null)
    {
        // 0) water（喝水）：必须在 feed/supplement 之前判定，避免"喝10ml水"被误判为喂奶或补给
        if (IsWaterLike(text))
        {
            return ParseWater(text, now);
        }

        // 0b) supplement（用药/营养）：必须在 feed 之前判定，避免"喝了半包药"被误判为喂奶
        if (IsSupplementLike(text))
        {
            return ParseSupplement(text, now);
        }

        // 1) 喂奶：奶量
        var feedMlMatch = FeedAmountRegex.Match(text);
        if (feedMlMatch.Success)
        {
            int? amount = int.TryParse(feedMlMatch.Groups[1].Value, out var a) ? a : null;
            var unit = feedMlMatch.Groups[2].Value; // ml / 毫升 / 奶粉 / 奶 / 母乳
            // 所有单位词（含"奶粉/母乳/奶"）都视为显式单位，置信度 0.6，避免触发 AI 升级
            var hasExplicitUnit = unit is "ml" or "毫升" or "mL" or "奶粉" or "母乳" or "奶";
            return new AiNoteParseItem
            {
                RecordType = RecordType.Feed,
                RecordSubType = FeedType.Bottle,
                Amount = amount,
                Time = ExtractTime(text, now),
                Summary = "瓶喂 " + amount + (unit is "ml" or "毫升" or "mL" ? "ml" : ""),
                Confidence = hasExplicitUnit ? 0.6 : 0.5,
                Source = ParseSource.Rule,
            };
        }

        // 1b) 纯数字喂奶：用户省略单位（如"喝了110"、"3点喝了90"）
        // 育儿语境下"喝+数字"默认指奶量 ml，按瓶喂配方奶处理
        var feedBareMatch = FeedBareAmountRegex.Match(text);
        if (feedBareMatch.Success)
        {
            int? amount = int.TryParse(feedBareMatch.Groups[1].Value, out var a) ? a : null;
            return new AiNoteParseItem
            {
                RecordType = RecordType.Feed,
                RecordSubType = FeedType.Bottle,
                Amount = amount,
                Time = ExtractTime(text, now),
                Summary = "瓶喂 " + amount + "ml",
                Confidence = 0.5, // 省略单位推断，置信度略低于显式单位
                Source = ParseSource.Rule,
            };
        }

        // 亲喂（右单位可选，兼容"左10右15分"省略中间单位的写法）
        var breastMatch = BreastRegex.Match(text);
        if (breastMatch.Success)
        {
            var left = int.TryParse(breastMatch.Groups[1].Value, out var l) ? l : 0;
            var right = int.TryParse(breastMatch.Groups[2].Value, out var r) ? r : 0;
            return new AiNoteParseItem
            {
                RecordType = RecordType.Feed,
                RecordSubType = FeedType.Breast,
                LeftDuration = left,
                RightDuration = right,
                Time = ExtractTime(text, now),
                Summary = $"亲喂 左{left} 右{right}分钟",
                Confidence = 0.6,
                Source = ParseSource.Rule,
            };
        }

        // 2) 换尿布（含大便/小便相关各种口语表述）
        if (IsDiaperLike(text))
        {
            return ParseDiaper(text, now);
        }

        // 3) 睡眠
        var sleepMatch = SleepDurationRegex.Match(text);
        var hasSleepKw = text.Contains("睡") || text.Contains("入睡") || text.Contains("小睡") || text.Contains("睡到") || text.Contains("睡觉");
        // 提取"X睡到Y"格式的起止时间
        var (sleepStart, sleepEnd) = ExtractSleepRange(text);

        if (sleepMatch.Success && hasSleepKw)
        {
            var st = sleepStart ?? ExtractTime(text, now);
            return new AiNoteParseItem
            {
                RecordType = RecordType.Sleep,
                Duration = int.TryParse(sleepMatch.Groups[1].Value, out var d) ? d : null,
                Time = st,
                StartTime = st,
                EndTime = sleepEnd,
                Summary = sleepMatch.Groups[1].Value + "分钟睡眠",
                Confidence = 0.6,
                Source = ParseSource.Rule,
            };
        }
        // "X点Y睡到A点B" 格式：计算时长
        if (!sleepMatch.Success && text.Contains("睡到"))
        {
            var dur = TryCalcSleepDuration(text);
            if (dur.HasValue)
            {
                var st = sleepStart ?? ExtractTime(text, now);
                return new AiNoteParseItem
                {
                    RecordType = RecordType.Sleep,
                    Duration = dur,
                    Time = st,
                    StartTime = st,
                    EndTime = sleepEnd,
                    Summary = dur + "分钟睡眠",
                    Confidence = 0.6,
                    Source = ParseSource.Rule,
                };
            }
        }
        if (hasSleepKw)
        {
            var st = sleepStart ?? ExtractTime(text, now);
            return new AiNoteParseItem
            {
                RecordType = RecordType.Sleep,
                Time = st,
                StartTime = st,
                EndTime = sleepEnd,
                Summary = "睡眠",
                Confidence = 0.55,
                Source = ParseSource.Rule,
            };
        }

        // 4) 体温
        var tempMatch = TempRegex.Match(text);
        if (tempMatch.Success)
        {
            var t = decimal.TryParse(tempMatch.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : (decimal?)null;
            return new AiNoteParseItem
            {
                RecordType = RecordType.Temperature,
                Temperature = t,
                Time = ExtractTime(text, now),
                Summary = t.HasValue ? $"体温 {t}℃" : "体温",
                Confidence = 0.6,
                Source = ParseSource.Rule,
            };
        }

        // 5) 身高体重
        var growthMatch = GrowthRegex.Match(text);
        if (growthMatch.Success)
        {
            decimal? h = decimal.TryParse(growthMatch.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var hv) ? hv : null;
            decimal? w = growthMatch.Groups[2].Success && decimal.TryParse(growthMatch.Groups[2].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var wv) ? wv : null;
            return new AiNoteParseItem
            {
                RecordType = RecordType.Growth,
                Height = h,
                Weight = w,
                Time = ExtractTime(text, now),
                Summary = $"身高{h}cm 体重{w}kg",
                Confidence = 0.55,
                Source = ParseSource.Rule,
            };
        }

        // 6) 辅食：含"辅食/泥/粥/米粉/面条"或"吃了X克/勺/碗"
        if (TryParseComplementary(text, out var compItem, now)) return compItem;

        // 7) 吸奶：含"吸奶/吸了Xml"
        if (TryParsePump(text, out var pumpItem, now)) return pumpItem;

        // 8) 异常：含"发烧/咳嗽/呕吐/腹泻/异常"
        if (TryParseAbnormal(text, out var abnItem, now)) return abnItem;

        // 兜底
        return new AiNoteParseItem
        {
            RecordType = RecordType.Activity,
            Note = text,
            Time = ExtractTime(text, now),
            Summary = "未识别记录",
            Confidence = 0.2,
            Source = ParseSource.Rule,
        };
    }

    #endregion

    #region Water（喝水）分支

    /// <summary>
    /// 判断文本是否为喝水（含"水"且含"喝/饮"或 ml/毫升 量词）。须在 feed/supplement 之前判定。
    /// 但若文本同时含"奶/奶粉/母乳"等喂奶关键词，说明是复合句（如"喝了110奶粉和10ml水"），
    /// 不应整体判定为 water（否则丢失 feed 记录），交给后续切分/解析处理。
    /// 无动词但有 ml 量词也判定为 water（如切分后的"20ml水"）。
    /// </summary>
    private static bool IsWaterLike(string text)
    {
        if (!text.Contains("水"))
            return false;
        // 复合句：同时含喂奶关键词，不整体判定为 water
        if (text.Contains("奶") || text.Contains("母乳"))
            return false;
        // 含"喝/饮"动词，或含 ml/毫升 量词（如"20ml水"）均判定为 water
        return text.Contains("喝") || text.Contains("饮") || MlAmountRegex.IsMatch(text);
    }

    /// <summary>
    /// 提取离"水"字最近的 ml 量，避免复合句（如"90ml奶粉和20ml水"）中取到喂奶的量。
    /// </summary>
    private static int? ExtractMlAmountNearestToWater(string text)
    {
        if (!text.Contains("水")) return null;
        var waterIndex = text.IndexOf("水");
        var matches = MlAmountRegex.Matches(text);
        if (matches.Count == 0) return null;
        Match? bestMatch = null;
        int bestDist = int.MaxValue;
        foreach (Match m in matches)
        {
            int dist = Math.Abs(m.Index - waterIndex);
            if (dist < bestDist)
            {
                bestDist = dist;
                bestMatch = m;
            }
        }
        return bestMatch is not null && int.TryParse(bestMatch.Groups[1].Value, out var ml) ? ml : null;
    }

    /// <summary>解析喝水记录。</summary>
    private static AiNoteParseItem ParseWater(string text, DateTime? now = null)
    {
        int? amountMl = ExtractMlAmountNearestToWater(text);

        return new AiNoteParseItem
        {
            RecordType = RecordType.Water,
            Amount = amountMl,
            Time = ExtractTime(text, now),
            Summary = amountMl.HasValue ? $"喝水{amountMl}ml" : "喝水",
            Confidence = 0.6,
            Source = ParseSource.Rule,
        };
    }

    #endregion

    #region Diaper（尿布）分支

    /// <summary>判断是否为换尿布表述。</summary>
    private static bool IsDiaperLike(string text)
    {
        return text.Contains("尿布") || text.Contains("换尿") || text.Contains("嘘嘘") || text.Contains("便便")
            || text.Contains("拉屎") || text.Contains("拉尿")
            || text.Contains("又尿又拉") || text.Contains("又拉又尿")
            || text.Contains("大便") || text.Contains("小便") || text.Contains("拉了") || text.Contains("臭臭")
            || text.Contains("粑粑") || text.Contains("拉臭") || text.Contains("尿尿")
            || Regex.IsMatch(text, @"(^|[^布])尿了") || Regex.IsMatch(text, @"(^|[^布])便了");
    }

    /// <summary>解析换尿布记录。</summary>
    private static AiNoteParseItem ParseDiaper(string text, DateTime? now = null)
    {
        if (text.Contains("干爽") || text.Contains("干燥"))
        {
            return new AiNoteParseItem
            {
                RecordType = RecordType.Diaper,
                RecordSubType = DiaperType.Dry,
                DiaperType = DiaperType.Dry,
                Time = ExtractTime(text, now),
                Summary = "换尿布 干爽",
                Confidence = 0.6,
                Source = ParseSource.Rule,
            };
        }
        var content = text.Replace("尿布", "").Replace("换尿", "").Replace("小便", "");
        // 大便判定：含"便/屎/粑/臭"或单独"拉"字（"拉"在育儿语境默认指大便）
        // 注意：content 已 Replace 掉"尿布/换尿/小便"，避免"小便"含"便"字被误判为 dirty
        bool hasDirty = content.Contains("便") || content.Contains("屎") || content.Contains("粑")
            || content.Contains("臭") || content.Contains("拉");
        // 小便判定：content 中"尿"字（"尿布/换尿"已 Replace），或显式"嘘嘘/小便"
        bool hasWet = content.Contains("尿") || text.Contains("嘘") || text.Contains("小便");
        string sub = (hasDirty, hasWet) switch
        {
            (true, true) => DiaperType.Both,
            (true, false) => DiaperType.Dirty,
            (false, true) => DiaperType.Wet,
            _ => DiaperType.Dry,
        };
        // 提取颜色/性状描述作为备注（如"黄绿色"、"稀"、"糊状"）
        var note = ExtractDiaperNote(text);
        return new AiNoteParseItem
        {
            RecordType = RecordType.Diaper,
            RecordSubType = sub,
            DiaperType = sub,
            Note = note,
            Time = ExtractTime(text, now),
            Summary = "换尿布 " + sub + (string.IsNullOrEmpty(note) ? "" : " " + note),
            Confidence = 0.6,
            Source = ParseSource.Rule,
        };
    }

    /// <summary>
    /// 从文本中提取尿布记录的颜色/性状描述作为备注。
    /// 识别"黄绿色/金黄色/墨绿色/黑色/棕色"等颜色词，以及"稀/糊状/硬/软"等性状词。
    /// 去掉时间、动作词、尿布关键词后，剩余的描述性文字作为备注。
    /// </summary>
    private static string? ExtractDiaperNote(string text)
    {
        // 颜色词正则：X色（如黄色、绿色、黄绿色、金黄色、墨绿色、棕褐色等）
        var colorMatch = Regex.Match(text, @"(?:黄|绿|黑|棕|褐|金|墨|灰|白|红)[颜色]?(?:绿|黄|黑|棕|褐|色)?色?");
        // 性状词正则：稀/糊状/硬/软/水样/蛋花状等
        var consistencyMatch = Regex.Match(text, @"稀|糊状?|水样|蛋花样?|硬|软|成形|黏液|泡沫样?|奶瓣");
        var parts = new List<string>();
        if (colorMatch.Success) parts.Add(colorMatch.Value);
        if (consistencyMatch.Success) parts.Add(consistencyMatch.Value);
        return parts.Count > 0 ? string.Join(" ", parts) : null;
    }

    #endregion

    #region Complementary（辅食）分支

    /// <summary>尝试解析辅食记录。识别"X泥/Y粥"等关键词 + "X克/勺/碗"食量。</summary>
    private static bool TryParseComplementary(string text, out AiNoteParseItem item, DateTime? now = null)
    {
        var hasFoodKw = CompFoodKeywords.Any(text.Contains);
        var amountMatch = Regex.Match(text, @"(\d+(?:\.\d+)?)\s*(克|g|个|勺|碗)");
        var hasAmount = amountMatch.Success;
        // 含辅食关键词，或含食量单位且含"吃"字
        if (!hasFoodKw && !(hasAmount && text.Contains("吃")))
        {
            item = null!;
            return false;
        }
        string? amountText = null, amountUnit = null;
        if (hasAmount)
        {
            amountText = amountMatch.Groups[1].Value;
            amountUnit = amountMatch.Groups[2].Value == "g" ? "克" : amountMatch.Groups[2].Value;
        }
        // 提取食物名称：去掉时间/数量/单位/动词后的剩余文本
        // 时间表达优先整体去除（含"17点20"、"8:30"、"11点半"），避免数字残留污染食材名
        var foodName = TimeRegex.Replace(text, "")
            // 兜底：去掉残留的纯数字时间片段（如"17点20"去掉"17点"后残留的"20"）
            .Replace("昨天", "").Replace("今天", "")
            .Replace("早上", "").Replace("早晨", "")
            .Replace("中午", "")
            .Replace("下午", "").Replace("傍晚", "")
            .Replace("晚上", "").Replace("夜里", "").Replace("夜间", "").Replace("凌晨", "")
            .Replace("今早", "").Replace("今晚", "");
        // 去掉模糊时间词残留（"9点50左右"去掉"9点50"后残留"左右"）
        foodName = foodName.Replace("左右", "");
        // 去掉残留的数字+点/分/时（如"20分"）
        foodName = Regex.Replace(foodName, @"\d+[点分时:：]\d*", "");
        // 去掉数量+单位（阿拉伯数字，如"20克"、"1个"、"0.5碗"）
        foodName = Regex.Replace(foodName, @"\d+(?:\.\d+)?\s*(?:克|g|个|勺|碗|ml|毫升)", "");
        // 去掉"小半碗"/"大半碗"整体（必须在中文数字+量词之前，避免"半碗"被先去掉残留"小"/"大"）
        foodName = Regex.Replace(foodName, @"[大小]?半(?:碗|勺|包|个)", "");
        // 去掉中文数字+量词（如"一个"、"半个"、"两碗"）
        foodName = Regex.Replace(foodName, @"[一二三四五六七八九十两半几多]\s*(?:个|碗|勺|包|克|g|ml|毫升)", "");
        // 去掉残留的纯数字（如"17点20"残留的"20"）
        foodName = Regex.Replace(foodName, @"\d+", "");
        // 去掉描述性尾句/感慨语（如"今天吃的多"、"吃得多"、"今天吃得多"）
        // 在食材列表场景中，这些不是食材名，混入会污染 foodName
        foodName = Regex.Replace(foodName, @"今天吃(?:得|的)多|吃(?:得|的)多|今天吃(?:得|的)少|吃(?:得|的)少", "");
        // 去掉动词/泛义词
        foodName = foodName.Replace("吃了", "").Replace("吃", "").Replace("辅食", "").Replace("的", "");
        // 去掉连接词"和"→顿号（食材列表场景统一分隔符）
        foodName = foodName.Replace("和", "、");
        foodName = foodName.Trim('，', '、', ' ', '：', ':');
        if (string.IsNullOrWhiteSpace(foodName)) foodName = "辅食";
        // 统一逗号为顿号（食材列表场景）
        foodName = foodName.Replace(',', '、').Replace('，', '、');
        // 根据食材名自动推断分类标签（如 "米粉、肝粉" → ["主食","肉蛋"]）
        var foodTypes = FoodCategoryMapper.ExtractCategories(foodName);

        item = new AiNoteParseItem
        {
            RecordType = RecordType.Complementary,
            FoodName = foodName,
            FoodTypes = foodTypes,
            AmountText = amountText,
            AmountUnit = amountUnit,
            Time = ExtractTime(text, now),
            Summary = $"辅食 {foodName}{(amountText is null ? "" : $" {amountText}{amountUnit}")}",
            Confidence = 0.5,
            Source = ParseSource.Rule,
        };
        return true;
    }

    #endregion

    #region Pump（吸奶）分支

    /// <summary>尝试解析吸奶记录。识别"吸奶/吸了Xml"。</summary>
    private static bool TryParsePump(string text, out AiNoteParseItem item, DateTime? now = null)
    {
        if (!text.Contains("吸奶") && !(text.Contains("吸") && text.Contains("ml")))
        {
            item = null!;
            return false;
        }
        int? amount = null;
        var mlMatch = MlAmountRegex.Match(text);
        if (mlMatch.Success && int.TryParse(mlMatch.Groups[1].Value, out var ml))
            amount = ml;
        item = new AiNoteParseItem
        {
            RecordType = RecordType.Pump,
            Amount = amount,
            Time = ExtractTime(text, now),
            Summary = amount.HasValue ? $"吸奶{amount}ml" : "吸奶",
            Confidence = 0.5,
            Source = ParseSource.Rule,
        };
        return true;
    }

    #endregion

    #region Abnormal（异常）分支

    /// <summary>尝试解析异常记录。识别发烧/咳嗽/呕吐/腹泻等症状关键词。</summary>
    private static bool TryParseAbnormal(string text, out AiNoteParseItem item, DateTime? now = null)
    {
        if (!AbnKeywords.Any(text.Contains))
        {
            item = null!;
            return false;
        }
        decimal? temp = null;
        var tm = TempRegex.Match(text);
        if (tm.Success && decimal.TryParse(tm.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var t))
            temp = t;
        item = new AiNoteParseItem
        {
            RecordType = RecordType.Abnormal,
            Temperature = temp,
            Note = text,
            Time = ExtractTime(text, now),
            Summary = temp.HasValue ? $"异常 体温{temp}℃" : "异常症状",
            Confidence = 0.5,
            Source = ParseSource.Rule,
        };
        return true;
    }

    #endregion

    #region Supplement（用药/营养）分支

    /// <summary>判断文本是否为用药/营养补充（supplement）。</summary>
    private static bool IsSupplementLike(string text)
    {
        // 剂型关键词：含这些词基本可判定为 supplement
        if (text.Contains("颗粒") || text.Contains("冲剂") || text.Contains("糖浆")
            || text.Contains("滴剂") || text.Contains("药片") || text.Contains("胶囊")
            || text.Contains("药丸") || text.Contains("吃药") || text.Contains("服药"))
            return true;

        // 营养补充关键词（"维生素"覆盖"维生素AD/ad/A/D3"等变体；"AD"独立检测以防单独使用）
        if (text.Contains("维生素") || text.Contains("维D") || text.Contains("维D3") || text.Contains("D3")
            || text.Contains("DHA") || text.Contains("AD") || text.Contains("ad")
            || text.Contains("益生菌") || text.Contains("鱼肝油") || text.Contains("钙剂")
            || text.Contains("补钙") || text.Contains("补铁") || text.Contains("补锌"))
            return true;

        // 含"包/粒/滴"单位 + 药品/营养品语义词（排除"奶包"等干扰）
        if ((text.Contains("包") || text.Contains("粒") || text.Contains("滴"))
            && (text.Contains("喝") || text.Contains("吃") || text.Contains("服"))
            && !text.Contains("奶"))
            return true;

        return false;
    }

    /// <summary>解析用药/营养补充记录。</summary>
    private static AiNoteParseItem ParseSupplement(string text, DateTime? now = null)
    {
        // 区分 medicine / nutrition
        // nutrition：营养补充剂（维生素/维D/益生菌等；喝水已由 ParseWater 提前处理）
        bool isNutrition = text.Contains("维生素") || text.Contains("维D") || text.Contains("维D3") || text.Contains("D3")
            || text.Contains("DHA") || text.Contains("AD") || text.Contains("ad")
            || text.Contains("益生菌") || text.Contains("鱼肝油") || text.Contains("钙剂")
            || text.Contains("补钙") || text.Contains("补铁") || text.Contains("补锌");
        string sub = isNutrition ? "nutrition" : "medicine";

        // 提取剂量（如"半包"、"1粒"、"5滴"、"10ml"）→ 拆分为 dose(数值) + doseUnit(单位)
        string? dose = null;
        string? doseUnit = null;
        int? amountMl = null;
        var dosageMatch = Regex.Match(text, @"(半包|半粒|半滴|\d+(?:\.\d+)?\s*(?:ml|毫升|包|粒|滴|片|丸))");
        if (dosageMatch.Success)
        {
            var dosage = dosageMatch.Groups[1].Value;
            // 拆分数值与单位
            var splitMatch = Regex.Match(dosage, @"^(\d+(?:\.\d+)?)\s*(ml|毫升|包|粒|滴|片|丸)$");
            if (splitMatch.Success)
            {
                dose = splitMatch.Groups[1].Value;
                doseUnit = splitMatch.Groups[2].Value == "毫升" ? "ml" : splitMatch.Groups[2].Value;
                if (doseUnit == "ml" && int.TryParse(dose, out var ml))
                    amountMl = ml;
            }
            else if (dosage == "半包") { dose = "0.5"; doseUnit = "包"; }
            else if (dosage == "半粒") { dose = "0.5"; doseUnit = "粒"; }
            else if (dosage == "半滴") { dose = "0.5"; doseUnit = "滴"; }
            else { dose = dosage; } // 兜底：整体作为 dose 文本
        }

        // 提取药品/营养品名称：去掉时间、剂量、动作词后的剩余内容
        var name = ExtractSupplementName(text);

        // Summary 用人类可读的"剂量+单位"拼接（如"半包 宝泰康颗粒"）
        var doseDisplay = (dose, doseUnit) switch
        {
            ("0.5", "包") => "半包",
            ("0.5", "粒") => "半粒",
            ("0.5", "滴") => "半滴",
            (string d, string u) => d + u,
            (string d, null) => d,
            _ => "",
        };

        return new AiNoteParseItem
        {
            RecordType = RecordType.Supplement,
            RecordSubType = sub,
            Amount = amountMl,
            Name = name,
            Dose = dose,
            DoseUnit = doseUnit,
            Note = string.IsNullOrEmpty(name) ? text : null,
            Time = ExtractTime(text, now),
            Summary = (string.IsNullOrEmpty(doseDisplay) ? "" : doseDisplay + " ") + (name ?? (isNutrition ? "补充剂记录" : "用药记录")),
            Confidence = 0.5,
            Source = ParseSource.Rule,
        };
    }

    /// <summary>从文本中提取药品/营养品名称（去掉日期、时间、时段词、剂量、动作词）。</summary>
    private static string? ExtractSupplementName(string text)
    {
        var s = text;
        // 去掉绝对日期（"11月28日/11月28号/2026-11-28/2026/11/28"），避免日期混入名称
        s = AbsoluteFullDateRegex.Replace(s, "");
        s = AbsoluteMonthDayRegex.Replace(s, "");
        // 去掉相对日期词（"大前天/前天/昨天/昨晚/昨夜"）
        s = Regex.Replace(s, @"大前天|前天|昨天|昨晚|昨夜", "");
        // 去掉时间（含"8:17"、"8点17"等）
        s = TimeRegex.Replace(s, "");
        // 去掉时段词（"早上/早晨/上午/中午/下午/傍晚/晚上/夜里/夜间/半夜"）
        s = Regex.Replace(s, @"早上|早晨|上午|中午|下午|傍晚|晚上|夜里|夜间|半夜|今早|今晚|昨日|明天", "");
        // 去掉时间整点词（"8点整"的"整"字残留）
        s = Regex.Replace(s, @"整", "");
        // 去掉剂量
        s = Regex.Replace(s, @"半包|半粒|半滴|\d+(?:\.\d+)?\s*(?:ml|毫升|包|粒|滴|片|丸)", "");
        // 去掉动作词
        s = Regex.Replace(s, @"喝了|喝了|吃了|服用|服了|喝|吃|服", "");
        // 去掉常见停用词
        s = Regex.Replace(s, @"的|了|一点|一些", "");
        // 去掉所有标点（含中间的逗号，避免"整，D3"这种残留）
        s = Regex.Replace(s, @"[,，。、；;！!]", "");
        s = s.Trim(' ');
        return string.IsNullOrWhiteSpace(s) ? null : s;
    }

    #endregion

    #region 时间解析辅助

    /// <summary>
    /// 从文本中提取时间。
    /// 默认返回 "HH:mm" 格式；当文本含"昨晚/昨天/前天"等相对日期词时，
    /// 返回 "yyyy-MM-dd HH:mm" 完整格式（基于今天偏移），避免凌晨补记时日期归属错误。
    /// 无法提取则返回 null。
    /// </summary>
    public static string? ExtractTime(string text, DateTime? now = null)
    {
        var m = TimeRegex.Match(text);
        if (m.Success)
        {
            var hh = ParseHourGroup(m.Groups[1]);
            var mm = ParseMinuteGroup(m.Groups[2]);
            if (hh < 0 || hh > 23 || mm < 0 || mm > 59) return null;

            var n = now ?? DateTime.Now;
            // 原文已给出显式日期（"昨天/前天"或"11月28日"）时不再做"取最近过去时刻"推断：
            // 候选时刻应落在用户指定的那一天，用今天做基准会把小时推到错误时刻
            bool hasExplicitDate = HasExplicitDate(text, n);

            // 处理 12 小时制表述：
            // 1) 显式 PM 时段词（下午/晚上/傍晚/夜里/夜晚）+ 1~11 点 → +12
            // 2) 显式 AM 时段词（上午/早上/凌晨/清晨）→ 保持 AM
            // 3) 无时段词 → 取最近的过去时刻（AM/PM 两个候选中选 <= 当前且最近的）
            if (hh < 12)
            {
                bool isExplicitPm = text.Contains("晚上") || text.Contains("下午") || text.Contains("傍晚") || text.Contains("夜里") || text.Contains("夜晚");
                bool isExplicitAm = text.Contains("上午") || text.Contains("早上") || text.Contains("凌晨") || text.Contains("清晨");
                if (isExplicitPm)
                {
                    hh += 12;
                }
                else if (!isExplicitAm && !hasExplicitDate)
                {
                    // 无显式时段词：取最近的过去时刻
                    // 候选 AM 时刻 = today hh:mm；候选 PM 时刻 = today (hh+12):mm
                    // 选择 <= 当前时间且最近的；若都 > 当前时间（罕见，如当前 1:00 输入"2点"），取 AM
                    var amCandidate = new DateTime(n.Year, n.Month, n.Day, hh, mm, 0);
                    var pmCandidate = new DateTime(n.Year, n.Month, n.Day, hh + 12, mm, 0);
                    if (pmCandidate <= n && (amCandidate > n || pmCandidate > amCandidate))
                        hh += 12; // PM 候选更近且已过去
                    // 否则保持 AM
                }
                // 显式 AM 保持不变
            }
            var hhMm = $"{hh:D2}:{mm:D2}";

            // 相对日期词：返回完整日期时间，避免 NormalizeTime 用 DateTime.Today 拼成今天
            var dateOffset = GetRelativeDateOffset(text);
            if (dateOffset.HasValue)
                return n.Date.AddDays(dateOffset.Value).ToString("yyyy-MM-dd ") + hhMm;
            // 绝对日期（如"11月28日11:40"）：同样返回完整日期时间，避免落到今天
            if (TryExtractAbsoluteDate(text, n, out var absDate))
                return absDate.ToString("yyyy-MM-dd ") + hhMm;
            return hhMm;
        }
        return null;
    }

    /// <summary>
    /// 识别文本中的相对日期词，返回相对于"今天"的偏移天数。
    /// 昨晚/昨天/昨夜 → -1；前天 → -2；大前天 → -3。
    /// 不含相对日期词返回 null（包括"今天/今早/今晚"，这些就是今天，偏移 0 但不特殊处理）。
    /// </summary>
    private static int? GetRelativeDateOffset(string text)
    {
        if (text.Contains("昨晚") || text.Contains("昨天") || text.Contains("昨夜"))
            return -1;
        if (text.Contains("大前天"))
            return -3;
        if (text.Contains("前天"))
            return -2;
        return null;
    }

    /// <summary>
    /// 从文本中提取绝对日期（"11月28日"/"11月28号"/"2026-11-28"/"2026/11/28"）。
    /// 未提年份时默认取今年；若日期晚于今天则取去年（跨年补记，如 12 月说"12月25日"）。
    /// </summary>
    private static bool TryExtractAbsoluteDate(string text, DateTime now, out DateTime date)
    {
        date = default;
        if (string.IsNullOrWhiteSpace(text)) return false;

        // 带年份的完整日期：2026-11-28 / 2026/11/28
        var full = AbsoluteFullDateRegex.Match(text);
        if (full.Success)
        {
            if (!int.TryParse(full.Groups[1].Value, out var y)
                || !int.TryParse(full.Groups[2].Value, out var mo)
                || !int.TryParse(full.Groups[3].Value, out var d)) return false;
            if (mo < 1 || mo > 12 || d < 1 || d > DateTime.DaysInMonth(y, mo)) return false;
            date = new DateTime(y, mo, d);
            return true;
        }

        // 月日形式：11月28日 / 11月28号（年份推断）
        var md = AbsoluteMonthDayRegex.Match(text);
        if (!md.Success) return false;
        if (!int.TryParse(md.Groups[1].Value, out var month)
            || !int.TryParse(md.Groups[2].Value, out var day)) return false;
        if (month < 1 || month > 12) return false;
        var year = now.Year;
        if (day < 1 || day > DateTime.DaysInMonth(year, month)) return false;
        var candidate = new DateTime(year, month, day);
        // 日期晚于今天 → 取去年（跨年补记场景）
        if (candidate.Date > now.Date) candidate = candidate.AddYears(-1);
        date = candidate;
        return true;
    }

    /// <summary>文本是否含显式日期（相对日期词"昨天/前天"或绝对日期"11月28日"）。</summary>
    private static bool HasExplicitDate(string text, DateTime now)
        => GetRelativeDateOffset(text).HasValue || TryExtractAbsoluteDate(text, now, out _);

    /// <summary>时间字符串是否已含日期部分（如 "2026-11-28 11:40"）。</summary>
    private static bool HasDatePart(string time)
        => AbsoluteFullDateRegex.IsMatch(time) || AbsoluteMonthDayRegex.IsMatch(time);

    /// <summary>计算"X点Y睡到A点B"格式睡眠时长（分钟）。支持 12 小时制跨午/跨日。</summary>
    private static int? TryCalcSleepDuration(string text)
    {
        var m = SleepRangeRegex.Match(text);
        if (!m.Success) return null;
        var sh = ParseHourGroup(m.Groups[1]);
        if (sh < 0) return null;
        var sm = ParseMinuteGroup(m.Groups[2]);
        var eh = ParseHourGroup(m.Groups[3]);
        if (eh < 0) return null;
        var em = ParseMinuteGroup(m.Groups[4]);

        // 处理 12 小时制（含晚上/下午等修饰词则 +12）
        if (sh < 12 && (text.Contains("晚上") || text.Contains("下午") || text.Contains("傍晚") || text.Contains("夜里")))
            sh += 12;
        if (eh < 12 && (text.Contains("晚上") || text.Contains("下午") || text.Contains("傍晚") || text.Contains("夜里")))
        {
            // 只有结束时间跨越到下午才 +12（如 11点半睡到12点40，若含"晚上"则都 +12）
            // 简化处理：若开始时间已 +12，结束时间小于开始时间则 +12
            if (eh < sh) eh += 12;
        }
        // 若结束小时小于开始小时，说明跨午夜
        if (eh < sh) eh += 24;

        var startMin = sh * 60 + sm;
        var endMin = eh * 60 + em;
        var dur = endMin - startMin;
        return dur > 0 ? dur : null;
    }

    /// <summary>从"X睡到Y"格式提取睡眠起止时间，返回 ("HH:mm", "HH:mm")；无法提取则返回 (null, null)。</summary>
    private static (string? Start, string? End) ExtractSleepRange(string text)
    {
        var m = SleepRangeRegex.Match(text);
        if (!m.Success) return (null, null);
        var sh = ParseHourGroup(m.Groups[1]);
        var sm = ParseMinuteGroup(m.Groups[2]);
        var eh = ParseHourGroup(m.Groups[3]);
        var em = ParseMinuteGroup(m.Groups[4]);

        if (sh < 0 || sh > 23 || sm < 0 || sm > 59) return (null, null);
        if (eh < 0 || eh > 23 || em < 0 || em > 59) return (null, null);

        // 睡眠时间歧义修正：
        // "12点睡到3点35" 中 EndHour(3) < StartHour(12)，EndTime 可能是：
        //   a) 同天下午（+12 → 15:35，时长 3.5h 合理）
        //   b) 跨天凌晨（03:35，时长 15.5h 不合理）
        // 选择时长更短的解释（婴幼儿睡眠通常 0.5-6h，极少超过 14h）。
        // 例：23点睡到2点 → 跨天凌晨 3h（合理）vs 同天下午 15h（不合理）→ 保持凌晨。
        if (eh < sh && eh + 12 <= 23)
        {
            int startMins = sh * 60 + sm;
            int crossDayMins = (24 * 60 - startMins) + (eh * 60 + em);
            int sameDayPmMins = (eh + 12) * 60 + em - startMins;
            // 同天下午时长更短且非负 → 更合理的解释
            if (sameDayPmMins >= 0 && sameDayPmMins < crossDayMins)
            {
                eh += 12;
            }
        }

        return ($"{sh:D2}:{sm:D2}", $"{eh:D2}:{em:D2}");
    }

    /// <summary>解析分钟分组："半"=30, 空=0, 数字/中文数字=本身。</summary>
    internal static int ParseMinuteGroup(System.Text.RegularExpressions.Group g)
    {
        if (!g.Success) return 0;
        var v = g.Value;
        if (string.IsNullOrEmpty(v)) return 0;
        if (v == "半") return 30;
        return TryParseCnOrArabic(v, out var n) ? n : 0;
    }

    /// <summary>
    /// 解析小时分组：支持阿拉伯数字和中文数字（一/两/三.../十/十一.../二十三）。
    /// 失败返回 -1。
    /// </summary>
    internal static int ParseHourGroup(System.Text.RegularExpressions.Group g)
    {
        if (!g.Success) return -1;
        return TryParseCnOrArabic(g.Value, out var n) ? n : -1;
    }

    /// <summary>
    /// 尝试解析阿拉伯数字或中文数字为 int。
    /// 支持：0-23、零/一/两/二/三.../十/十一.../二十三。
    /// "两" 视为 2（口语习惯）。
    /// </summary>
    private static bool TryParseCnOrArabic(string s, out int value)
    {
        value = 0;
        if (string.IsNullOrEmpty(s)) return false;
        // 阿拉伯数字优先
        if (int.TryParse(s, out value)) return true;
        // 中文数字单字
        var single = new Dictionary<string, int>
        {
            ["零"] = 0, ["一"] = 1, ["二"] = 2, ["两"] = 2, ["三"] = 3, ["四"] = 4,
            ["五"] = 5, ["六"] = 6, ["七"] = 7, ["八"] = 8, ["九"] = 9, ["十"] = 10,
        };
        if (single.TryGetValue(s, out value)) return true;
        // "十X" = 10 + X（如 十一=11, 十二=12）
        if (s.Length == 2 && s[0] == '十' && single.TryGetValue(s[1].ToString(), out var x))
        {
            value = 10 + x;
            return true;
        }
        // "二十X" = 20 + X（如 二十一=21, 二十三=23）；"二十"=20
        if (s.Length == 3 && s.StartsWith("二十") && single.TryGetValue(s[2].ToString(), out var y))
        {
            value = 20 + y;
            return true;
        }
        if (s == "二十") { value = 20; return true; }
        return false;
    }

    #endregion

    #region 时间归一化（前后端共用）

    /// <summary>
    /// 将时间字符串归一化为指定格式。
    /// 支持 "HH:mm"、"11点半" 等中文时间、ISO 日期等输入。
    /// <paramref name="format"/> 传入 "O" 则输出 ISO 8601（前端本地存储），
    /// 传入 "yyyy-MM-dd HH:mm" 则输出后端格式。
    /// </summary>
    public static string NormalizeTime(string time, string format = "O")
    {
        // 优先尝试解析为完整日期时间（ISO 格式等）
        if (DateTime.TryParse(time, out var dt)) return dt.ToString(format);
        // 尝试解析中文时间格式（如"11点半"、"8:30"、"一点半"）
        var m = TimeRegex.Match(time);
        if (m.Success)
        {
            var hh = ParseHourGroup(m.Groups[1]);
            if (hh < 0) hh = DateTime.Now.Hour;
            var mm = ParseMinuteGroup(m.Groups[2]);
            var baseTime = DateTime.Today.Add(new TimeSpan(hh, mm, 0));
            return baseTime.ToString(format);
        }
        // 纯 "HH:mm" 格式
        if (Regex.IsMatch(time, @"^\d{1,2}:\d{2}$") && TimeSpan.TryParse(time, out var ts))
        {
            return DateTime.Today.Add(ts).ToString(format);
        }
        return DateTime.Now.ToString(format);
    }

    /// <summary>
    /// 对 LLM 返回的时间做"取最近过去时刻"后处理。
    /// 仅当原始输入文本不含显式时段词（上午/早上/凌晨/下午/晚上/傍晚/夜里/夜晚/清晨），
    /// 且 LLM 返回的时间小时数在 1~11 范围时，应用算法：
    /// - 计算 AM 候选（hh:mm）和 PM 候选（hh+12:mm）
    /// - 选 &lt;= 当前时间且最近的；都 > 当前时间则取 AM
    /// 这样可以修正 LLM 不遵守 prompt 规则导致的时间推断错误。
    /// 原文含显式日期（"昨天/前天"等相对日期词或"11月28日"等绝对日期）时原样返回：
    /// LLM 返回的日期即用户指定日期，不能用今天重建（会把"11月28日11:40"改成今天 11:40），
    /// 也不应再做 AM/PM 推断（会把 11:40 误推成 23:40）。
    /// </summary>
    public static string NormalizeAmbiguousTime(string llmTime, string originalText, string format = "yyyy-MM-dd HH:mm", DateTime? now = null)
    {
        // 原始输入含显式时段词，不干预
        bool isExplicitPm = originalText.Contains("晚上") || originalText.Contains("下午") || originalText.Contains("傍晚") || originalText.Contains("夜里") || originalText.Contains("夜晚");
        bool isExplicitAm = originalText.Contains("上午") || originalText.Contains("早上") || originalText.Contains("凌晨") || originalText.Contains("清晨");
        if (isExplicitPm || isExplicitAm) return llmTime;

        // 原始输入含显式日期：保留 LLM 返回的日期与时刻，不干预
        if (HasExplicitDate(originalText, now ?? DateTime.Now)) return llmTime;

        // 从原始输入提取用户实际说的小时数，判断是否为 24 小时制表述（13~23点）
        var timeMatch = TimeRegex.Match(originalText);
        if (timeMatch.Success)
        {
            var userHh = ParseHourGroup(timeMatch.Groups[1]);
            // 用户显式说了 13~23 点（24 小时制），不干预
            if (userHh >= 13 && userHh <= 23) return llmTime;
        }

        // 解析 LLM 返回的时间（支持 "HH:mm" 和 "yyyy-MM-dd HH:mm" 两种格式）
        int hh24, mm;
        if (TimeSpan.TryParse(llmTime, out var ts))
        {
            hh24 = ts.Hours;
            mm = ts.Minutes;
        }
        else if (DateTime.TryParse(llmTime, out var dt))
        {
            hh24 = dt.Hour;
            mm = dt.Minute;
        }
        else
        {
            return llmTime; // 无法解析，不干预
        }

        // 转为 12 小时制小时数（0点和12点都映射为12，但这两个值不触发歧义，下面会过滤）
        int hh12 = hh24 % 12;
        // 仅对 1~11 点范围做修正（0点和12点无 AM/PM 歧义）
        if (hh12 == 0) return llmTime;

        var n = now ?? DateTime.Now;
        var amCandidate = new DateTime(n.Year, n.Month, n.Day, hh12, mm, 0);
        var pmCandidate = new DateTime(n.Year, n.Month, n.Day, hh12 + 12, mm, 0);
        DateTime chosen;
        if (pmCandidate <= n && (amCandidate > n || pmCandidate > amCandidate))
            chosen = pmCandidate; // PM 候选更近且已过去
        else
            chosen = amCandidate; // 取 AM

        return chosen.ToString(format);
    }

    /// <summary>
    /// 对解析结果列表中的时间字段做归一化 + 12 小时制歧义修正（原地修改）。
    /// 仅处理非空 Time 字段；空 Time 由调用方决定如何兜底（继承前一条/当前时间）。
    /// 前后端 LLM 路径共用此方法，避免时间后处理逻辑重复实现。
    /// </summary>
    /// <param name="items">解析结果列表（原地修改 Time 字段）</param>
    /// <param name="originalText">原始输入文本，用于判断是否含时段词</param>
    /// <param name="now">"取最近过去时刻"的基准时间。前端不传（手机本地时区即用户时区）；后端必须传 ChinaTime.Now（服务器时区为 UTC）</param>
    public static void NormalizeTimeFields(List<AiNoteParseItem> items, string originalText, DateTime? now = null)
    {
        if (items is null || items.Count == 0) return;
        var n = now ?? DateTime.Now;
        foreach (var it in items)
        {
            if (string.IsNullOrEmpty(it.Time)) continue;
            var hadDate = HasDatePart(it.Time);
            var normalized = NormalizeTime(it.Time, "yyyy-MM-dd HH:mm");
            // 绝对日期兜底：原文含"11月28日"等绝对日期、但 LLM 只返回了 "HH:mm" 时，
            // 用解析出的日期替换 NormalizeTime 补的今天，避免记录落到今天
            if (!hadDate && TryExtractAbsoluteDate(originalText, n, out var absDate)
                && DateTime.TryParse(normalized, out var normDt))
            {
                normalized = absDate.Date.Add(normDt.TimeOfDay).ToString("yyyy-MM-dd HH:mm");
            }
            it.Time = NormalizeAmbiguousTime(normalized, originalText, "yyyy-MM-dd HH:mm", now);
        }
    }

    /// <summary>
    /// 将完整时间的日期部分与 "HH:mm" 时间部分拼接，支持跨日（endTime &lt; startTime 时日期 +1）。
    /// <paramref name="format"/> 传入 "O" 则输出 ISO 8601，传入 "yyyy-MM-dd HH:mm" 则输出后端格式。
    /// </summary>
    public static string CombineDateAndTime(string fullTime, string hhMm, string format = "O")
    {
        if (!DateTime.TryParse(fullTime, out var baseDt)) return fullTime;
        // 若 hhMm 是完整日期时间格式（如 LLM 返回 "2026-07-10 20:05"），直接归一化返回
        if (DateTime.TryParse(hhMm, out var fullT)) return fullT.ToString(format);
        if (!TimeSpan.TryParse(hhMm, out var t)) return fullTime;
        var result = baseDt.Date.Add(t);
        // 若结束时间小于开始时间，说明跨午夜，日期 +1
        if (t < baseDt.TimeOfDay) result = result.AddDays(1);
        return result.ToString(format);
    }

    #endregion

    #region 补给用药名称补全

    /// <summary>
    /// 系统默认补充剂标签（与前端 SupplementFormViewModel.SupplementCommonItems 一致）。
    /// 前后端共享，确保 server/local 两种解析路径返回的名称规范一致。
    /// 维D类统一为"维生素D3"，"维生素D"/"维D"/"维D3"作为别名由 NormalizeSupplementAlias 归一。
    /// </summary>
    public static readonly string[] DefaultSupplementNames = { "维生素D3", "益生菌", "DHA", "钙剂", "铁剂" };

    /// <summary>
    /// 系统默认用药标签（与前端 SupplementFormViewModel.MedicineCommonItems 一致）。
    /// </summary>
    public static readonly string[] DefaultMedicineNames = { "泰诺林", "布洛芬", "美林", "蒙脱石散", "口服补液盐" };

    /// <summary>
    /// 维D类补充剂的别名归一映射（输入 → 规范名）。
    /// 仅列维D相关别名，避免误伤"维生素AD"/"维生素A"等不同物质。
    /// 在 ResolveSupplementName 入口先做精确归一，再走候选匹配。
    /// </summary>
    private static readonly Dictionary<string, string> SupplementAliasMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["维生素D"] = "维生素D3",
        ["维D"] = "维生素D3",
        ["维D3"] = "维生素D3",
        ["维生素D3"] = "维生素D3",
    };

    /// <summary>
    /// 常见补充剂/营养品知识库（用于 AI 解析时名称补全，比表单默认标签更全）。
    /// 仅含药品通用名/通用类别名，不含品牌名（如伊可新、星鲨、妈咪爱等）。
    /// </summary>
    public static readonly string[] CommonSupplementKnowledge = DefaultSupplementNames.Concat(new[]
    {
        "维生素AD", "维生素A",
        "维生素K1", "复合维生素", "鱼肝油",
        "乳酸菌", "双歧杆菌", "枯草杆菌二联活菌",
        "藻油DHA", "ARA",
        "碳酸钙", "乳酸钙", "葡萄糖酸钙", "维生素D钙",
        "葡萄糖酸亚铁", "蛋白琥珀酸铁", "右旋糖酐铁",
        "葡萄糖酸锌", "甘草锌",
    }).ToArray();

    /// <summary>
    /// 常见药品知识库（用于 AI 解析时名称补全，比表单默认标签更全）。
    /// 仅含药品通用名/通用剂型名，不含品牌名（如思密达、百多邦、易坦静等）。
    /// </summary>
    public static readonly string[] CommonMedicineKnowledge = DefaultMedicineNames.Concat(new[]
    {
        // 退热镇痛
        "对乙酰氨基酚", "对乙酰氨基酚滴剂", "对乙酰氨基酚口服混悬液",
        "布洛芬混悬液", "布洛芬滴剂", "小儿布洛芬",
        "小儿氨酚黄那敏颗粒",
        // 止泻/胃肠
        "口服补液盐III", "口服补液盐III散",
        "枯草杆菌二联活菌颗粒", "布拉氏酵母菌", "醒脾养儿颗粒",
        // 止咳化痰
        "小儿止咳糖浆", "氨溴索", "盐酸氨溴索口服溶液",
        "小儿肺热咳喘口服液", "小儿化痰止咳颗粒",
        // 抗过敏
        "西替利嗪", "氯雷他定", "地氯雷他定",
        // 外用/皮肤
        "炉甘石洗剂", "氧化锌软膏", "红霉素软膏", "莫匹罗星软膏",
        // 中成药
        "宝泰康颗粒", "小儿七星茶颗粒", "保婴丹", "猴枣散",
        // 其他
        "生理盐水喷鼻剂", "海盐水喷雾",
    }).ToArray();

    /// <summary>
    /// 将 AI/规则解析返回的补给名称匹配到标签库，返回完整药剂名。
    /// 匹配优先级：精确匹配 → 包含匹配（取最长项）。
    /// 候选标签：同类型知识库优先（含表单默认标签 + 扩充知识库），跨类型知识库兜底；
    /// 前端可传入用户自定义标签作为额外候选（优先级最高）。
    /// 匹配不到则返回原始名称。
    /// </summary>
    /// <param name="aiName">AI/规则解析返回的名称</param>
    /// <param name="subType">子类型 medicine/supplement</param>
    /// <param name="extraCandidates">额外候选标签（前端传入用户自定义标签），同类型在前</param>
    public static string? ResolveSupplementName(string? aiName, string? subType, IEnumerable<string>? extraCandidates = null)
    {
        if (string.IsNullOrWhiteSpace(aiName)) return aiName;
        var raw = aiName.Trim();

        // 维D类别名归一："维生素D"/"维D"/"维D3" → "维生素D3"
        // 放在候选匹配前，确保所有路径返回统一名称，避免"维D"被包含匹配到"维生素D"等旧值
        if (SupplementAliasMap.TryGetValue(raw, out var normalized))
            return normalized;

        var isMedicine = subType == "medicine";
        var knowledgeSameType = isMedicine ? CommonMedicineKnowledge : CommonSupplementKnowledge;
        var knowledgeCrossType = isMedicine ? CommonSupplementKnowledge : CommonMedicineKnowledge;

        // 候选列表：额外候选（前端自定义，优先） → 同类型知识库 → 跨类型知识库
        var candidates = (extraCandidates ?? Array.Empty<string>())
            .Concat(knowledgeSameType)
            .Concat(knowledgeCrossType)
            .Distinct()
            .ToList();

        // 1. 精确匹配（忽略大小写）
        var exact = candidates.FirstOrDefault(c =>
            string.Equals(c, raw, StringComparison.OrdinalIgnoreCase));
        if (exact is not null) return exact;

        // 2. 包含匹配：AI 名称是某标签的子串（如"维D3"匹配"维生素D3"），或反过来
        // 优先选最长的匹配项（更具体）
        var contains = candidates
            .Where(c => c.Contains(raw, StringComparison.OrdinalIgnoreCase)
                     || raw.Contains(c, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(c => c.Length)
            .FirstOrDefault();
        if (contains is not null) return contains;

        return raw;
    }

    #endregion
}
