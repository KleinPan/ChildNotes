using System.Diagnostics;
using System.Text.Json;
using ChildNotes.Core.Constants;
using ChildNotes.Core.Exceptions;
using ChildNotes.Core.Services;
using ChildNotes.Infrastructure.External;
using ChildNotes.Shared.Constants;
using ChildNotes.Shared.Dtos;
using ChildNotes.Shared.Services;
using Microsoft.Extensions.Logging;

namespace ChildNotes.Infrastructure.Services;

/// <summary>
/// AI 智能记服务：将自然语言文本解析为一条或多条结构化育儿记录。
///
/// 解析策略（规则优先 + 智能升级）：
/// 1. 先用规则解析（0ms，覆盖 90% 常见输入：喂奶/睡眠/尿布/体温等）
/// 2. 规则置信度高（所有条目 ≥ 0.6）→ 直接返回
/// 3. 规则置信度低（有任一条目 &lt; 0.6）→ 调 AI 解析（1-3秒）
/// 4. AI 失败 → 用规则结果兜底（置信度下调到 0.4）
/// 5. ForceAi=true → 跳过规则直接走 AI
/// 6. 积分抵扣放行的调用（usePointsForOverage 且次数超限）强制走 AI；
///    AI 失败时退还抵扣积分并回滚次数，避免"扣了积分却只拿到规则结果"。
///
/// 支持复合语句切分（如"睡了一觉，喝了奶，换了尿布"→3条记录）。
/// 注意：本服务仅做解析，不落库；调用方需自行持久化。
///
/// 次数限制：非会员 10 次/天，会员 100 次/天（按自然日重置）。
/// 规则降级解析同样消耗次数（保证后端 AI 调用配额可控）。
/// 规则降级逻辑已提取到 ChildNotes.Shared/Services/AiNoteRuleParser，前后端共用。
/// </summary>
public partial class AiNoteService : IAiNoteService
{
    private readonly ILogger<AiNoteService> _logger;
    private readonly DeepSeekClient _ai;
    private readonly IMembershipService _membership;
    private readonly ICurrentUserService _current;
    private readonly PointsWalletService _wallet;

    private const string SystemPrompt = """
你是一名育儿记录解析助手。请将用户输入的自然语言文本解析为一条或多条结构化的育儿记录，并仅输出 JSON 数组。

支持的记录类型（recordType）：
- feed：喂奶（仅限奶类：瓶喂奶粉/母乳、亲喂；喝水不属于 feed）
- diaper：换尿布（含大小便相关表述，如"大便/便便/拉屎/拉了/臭臭/粑粑/拉臭/尿尿/嘘嘘"均归此类型）
- sleep：睡眠
- temperature：体温
- growth：身高体重
- supplement：补给（用药/营养补充，如维D、益生菌、药品等；不含喝水）
- water：喝水（独立类型，便于统计每日饮水量；amount=水量ml）
- pump：吸奶
- complementary：辅食
- abnormal：异常症状
- activity：活动

字段说明（缺失字段使用 null，不要编造）：
- recordType: 必填，上面列表中的值
- recordSubType: 子类型，如 feed 的 bottle/breast/expressed；diaper 的 wet/dirty/both/dry；supplement 的 medicine/nutrition；activity 的 play/outdoor/exercise
- time: 时间，默认 "HH:mm" 格式；若用户提到"昨晚/昨天/前天/大前天"等相对日期词，或"11月28日""11月28号""2026-11-28"等绝对日期，必须用完整 "yyyy-MM-dd HH:mm" 格式（相对日期基于当前日期偏移；绝对日期按用户所说日期，年份未提及则取最近的过去日期）。未提及时间则使用 null（后端将取当前时间）
- amount: 数值型，单位 ml（用于 feed 瓶喂、pump 总量等）
- duration: 数值型，单位分钟（用于 sleep、activity）
- startTime: sleep/activity 专用，开始时间，格式同 time；若只提到一个时间点则同时填 startTime 和 time
- endTime: sleep/activity 专用，结束时间，格式同 time；有明确结束时间时填写
- leftDuration / rightDuration: 数值型，分钟（用于 feed 亲喂、pump）
- temperature: 数值型，℃
- height: 数值型，cm
- weight: 数值型，kg
- diaperType: wet/dirty/both/dry（仅 diaper 类型使用，与 recordSubType 同义，二者任填其一）
- name: supplement 专用，药品/营养品名称（如"宝泰康颗粒"、"伊可新"、"维D"），不含剂量
- dose: supplement 专用，剂量数值文本（如"0.5"、"1"、"5"），不含单位
- doseUnit: supplement 专用，剂量单位（如"包"、"粒"、"ml"、"滴"），与 dose 分开
- foodName: complementary 专用，食物名称（如"南瓜泥"、"蛋黄"、"米粉"）。若一顿饭含多种食材，用顿号连接全部食材（如"米粉、肝粉、肉泥、核桃油、香蕉"），不要拆成多条
- foodTypes: complementary 专用，食材类型数组（如["蔬菜","水果","主食","肉蛋"]），可含多种类型
- amountText: complementary 专用，食量数值文本（如"20"、"半碗"）
- amountUnit: complementary 专用，食量单位（如"克"、"个"、"勺"、"碗"），与 amountText 分开
- note: 备注信息（如性状、颜色、补充说明；supplement 不要把 name/dose 塞进 note；diaper 的大便颜色/性状如"黄绿色"、"稀"、"糊状"放 note）
- summary: 一句话人类可读的总结（<=30 字）
- confidence: 解析置信度 0~1

输出要求：
1. 输出一个 JSON 数组 [...]，每个元素是一个记录对象。
2. 若输入只描述一件事，仍输出单元素数组 [{...}]。
3. 若输入描述多件事（用逗号、连词分隔且每件事是不同类型的事件），每件事对应数组中的一个元素。
   注意：同一事件的多个细节不拆分，如"11点吃米粉，肝粉，肉泥，核桃油，香蕉"是一顿辅食（5 种食材），
   应输出 1 条 complementary 记录，foodName="米粉、肝粉、肉泥、核桃油、香蕉"，不要拆成 5 条。
4. 只输出 JSON 数组，不要任何额外文字、解释或 Markdown 代码块。
5. 数值字段使用数字类型，不要加引号。
6. 模糊不清的输入也要尽力给出最可能的类型，confidence 相应降低。

示例：
输入"11点半睡到12点40，吃了130奶粉，喝10ml水"应输出：
[
  {"recordType":"sleep","time":"23:30","startTime":"23:30","endTime":"00:40","duration":70,"summary":"睡眠70分钟","confidence":0.9},
  {"recordType":"feed","recordSubType":"bottle","amount":130,"time":"23:30","summary":"瓶喂130ml","confidence":0.9},
  {"recordType":"water","amount":10,"time":"23:30","summary":"喝水10ml","confidence":0.8}
]
输入"昨天早上8点20吃了70，大便一次"应输出：
[
  {"recordType":"feed","recordSubType":"bottle","amount":70,"time":"2026-07-22 08:20","summary":"瓶喂70ml","confidence":0.9},
  {"recordType":"diaper","diaperType":"dirty","recordSubType":"dirty","time":"2026-07-22 08:20","summary":"换尿布 大便","confidence":0.9}
]
（注：同一次输入中的多条记录，若用户只提到一个时间，所有记录都应使用该时间，不要把后续记录的 time 置为 null）

输入"拉了大便"应输出：
[{"recordType":"diaper","diaperType":"dirty","recordSubType":"dirty","note":null,"summary":"换尿布 大便","confidence":0.9}]

输入"20:00拉黄绿色大便"应输出：
[{"recordType":"diaper","diaperType":"dirty","recordSubType":"dirty","time":"20:00","note":"黄绿色","summary":"换尿布 大便 黄绿色","confidence":0.9}]

输入"换尿布 便便"应输出：
[{"recordType":"diaper","diaperType":"dirty","recordSubType":"dirty","summary":"换尿布 便便","confidence":0.9}]

输入"吃了半包宝泰康颗粒"应输出：
[{"recordType":"supplement","recordSubType":"medicine","name":"宝泰康颗粒","dose":"0.5","doseUnit":"包","summary":"用药 宝泰康颗粒 半包","confidence":0.9}]

输入"吃了南瓜泥20克"应输出：
[{"recordType":"complementary","foodName":"南瓜泥","foodTypes":["蔬菜"],"amountText":"20","amountUnit":"克","summary":"辅食 南瓜泥 20克","confidence":0.9}]

输入"11点吃米粉，肝粉，肉泥，核桃油，香蕉"应输出：
[{"recordType":"complementary","foodName":"米粉、肝粉、肉泥、核桃油、香蕉","foodTypes":["主食","肉蛋","水果"],"time":"11:00","summary":"辅食 米粉等5种","confidence":0.9}]

输入"10点到11点做游戏"应输出：
[{"recordType":"activity","recordSubType":"play","time":"10:00","startTime":"10:00","endTime":"11:00","duration":60,"summary":"游戏 10:00-11:00","confidence":0.9}]

输入"户外散步30分钟"应输出：
[{"recordType":"activity","recordSubType":"outdoor","duration":30,"summary":"户外 30分钟","confidence":0.9}]

关键规则：
- "喝奶/吃奶/喂奶" → feed；"喝水/喝10ml水" → water（amount=水量ml）
- "吃药/吃半包XX颗粒" → supplement/medicine（name=药品名，dose=数值如"0.5"，doseUnit=单位如"包"）；"维D/益生菌" → supplement/nutrition
- "大便/便便/拉屎/拉了/臭臭/粑粑/拉臭" → diaper/dirty；"尿尿/嘘嘘/尿了" → diaper/wet；"又尿又拉" → diaper/both
- 时间"11点半"=11:30，"半"在分钟位表示30分
- 12 小时制时间解析（重要，取最近的过去时刻）：
  - 用户显式说"上午/早上/凌晨"等 AM 时段词 → 12 小时制时间按 AM 解析（如"早上5点"=05:00）
  - 用户显式说"下午/晚上/傍晚/夜里"等 PM 时段词 → 1~11 点 +12 转 24 小时制（如"下午5点"=17:00、"晚上8点"=20:00）
  - 用户未说时段词时（如"5点吃了奶"、"2点喝奶粉"）→ 取最近的过去时刻：
    * 计算 AM 候选（如 05:00）和 PM 候选（如 17:00），选择 <= 当前时间且最接近当前时间的那个
    * 若两个候选都已过去，选 PM（更近）；若都未到，选 AM（更早，假设刚发生）
    * 当前时间见上方"当前日期时间"
  - 示例（当前 08:49 时）："2点喝了奶粉" → time="02:00"（AM 候选 02:00 已过去6小时，PM 候选 14:00 未到，取已过去的 AM）
  - 示例（当前 15:00 时）："2点吃了奶" → time="14:00"（AM 候选 02:00 已过去13小时，PM 候选 14:00 已过去1小时，取更近的 PM）
  - 示例（当前 09:00 时）："5点吃了奶" → time="05:00"（AM 候选已过去，PM 候选未到，取 AM）
  - 示例（任意时间）："早上5点吃了奶" → time="05:00"（显式"早上"，强制 AM）
  - 示例（任意时间）："晚上8点睡了一觉" → time="20:00"（显式"晚上"，强制 PM）
- 相对日期词：含"昨晚/昨天/昨夜"则日期为今天-1；"前天"为今天-2；"大前天"为今天-3。此时 time 必须用 "yyyy-MM-dd HH:mm" 完整格式
  示例：若今天 2026-07-11，用户说"昨晚8:05吃了50ml奶粉" → time="2026-07-10 20:05"
  示例：若今天 2026-07-11，用户说"前天下午3点睡觉" → time="2026-07-09 15:00"
- 绝对日期：用户说出"X月Y日/X月Y号/yyyy-MM-dd"等具体日期时，time 必须用 "yyyy-MM-dd HH:mm" 完整格式，日期严格按用户所说；未提年份时取最近的过去日期（日期晚于今天则取去年）
  示例：若今天 2026-12-01，用户说"11月28日11:40给ad" → time="2026-11-28 11:40"（绝不能只返回 "11:40"，否则会被落到今天）
  示例：若今天 2026-12-01，用户说"12月25日8点吃了奶" → time="2025-12-25 08:00"（12月25日晚于今天，取去年）
  此时不要再按"取最近过去时刻"规则改动小时数：用户已给出明确日期，小时按原文照填
- 当前日期时间：{NowText}
""";

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    public AiNoteService(DeepSeekClient ai, ILogger<AiNoteService> logger, IMembershipService membership, ICurrentUserService current, PointsWalletService wallet)
    {
        _ai = ai;
        _logger = logger;
        _membership = membership;
        _current = current;
        _wallet = wallet;
    }

    public async Task<AiNoteParseBatchResponse> ParseAsync(AiNoteParseRequest req, string? babyId, bool usePointsForOverage = false, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(req?.Text))
            throw new BusinessException("记录文本不能为空", 400);

        var text = req.Text.Trim();
        if (text.Length > 500)
            throw new BusinessException("记录文本过长（最多 500 字）", 400);

        // [AI-LOG] 用户输入记录：时间戳 + 输入类型 + 截断后的文本（PII 控制：仅入口保留一次，截断到 60 字）
        _logger.LogInformation("[AI-LOG] 用户输入 | 时间={Time} 类型=NoteParse ParseMode={ParseMode} ForceAi={ForceAi} 文本={Text}",
            ChinaTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff"), req.ParseMode ?? "(null)", req.ForceAi, TruncateForLog(text, 60));

        // 每日次数限制：原子地检查额度并递增（防止并发绕过限制）
        var uid = _current.RequireUserId();
        var (ok, used) = await _membership.TryIncrementAiNoteUsageAsync(uid, ct);
        // 本次调用是否通过积分抵扣放行（用于强制走 AI + AI 失败时退还）
        var paidOverage = false;
        if (!ok)
        {
            // limit 仅供超限提示文案使用，懒加载避免与 TryIncrement 内部查询重复（未超限路径不查）
            var limit = await _membership.GetAiNoteDailyLimitAsync(uid, ct);
            if (!usePointsForOverage)
                throw new BusinessException($"今日 AI 记次数已用完（{used}/{limit}），升级会员可获得更多次数", 400, "AI_NOTE_LIMIT_EXCEEDED");

            // 超限积分抵扣：先原子扣抵扣积分（积分不足时 ChangeAsync 抛 INSUFFICIENT_POINTS 直接透传，
            // 此时次数未递增、积分未扣成功，无需回滚），成功后强制递增次数（允许超限）放行本次调用。
            // 会员/免费用户统一走此逻辑，不做区分。
            await _wallet.ChangeAsync(uid, -MembershipConstants.AiNoteOveragePointsCost, ct);
            used = await _membership.ForceIncrementAiNoteUsageAsync(uid, ct);
            paidOverage = true;
            _logger.LogInformation("[AI-LOG] 超限积分抵扣放行 | 用户={Uid} 抵扣积分={Points} 抵扣后已用次数={Used}/{Limit}",
                uid, MembershipConstants.AiNoteOveragePointsCost, used, limit);
        }

        // ===== 解析模式路由 =====
        // ParseMode 是新字段（fast/precise），ForceAi 是旧字段（兼容）。
        // 后端统一归并到 preferAi 标志：precise 模式或 ForceAi=true 都表示用户要求每次都调 AI。
        // - fast（默认）：规则置信度 ≥ 阈值且非复杂文本 → 直接返回（0ms），否则调 AI
        // - precise：跳过规则快速路径，每次都调 AI；AI 失败时仍走规则兜底
        var parseMode = string.IsNullOrEmpty(req.ParseMode) ? ParseMode.Fast : req.ParseMode;
        var preferAi = parseMode == ParseMode.Precise || req.ForceAi;

        // ===== 规则优先 + 智能升级 =====
        // 1. 先用规则解析（0ms）
        // 2. 非 preferAi 且规则置信度 ≥ 0.6 且非复杂文本 → 直接返回（快速路径）
        // 3. 否则调 AI 解析（1-3秒）；AI 失败则用规则结果兜底
        // 复杂文本启发式（ShouldForceAi）：长文本或多逗号场景规则无法准确剥离描述性语句，
        // 应交由 AI 处理；规则解析仍会作为 AI 失败时的兜底执行。
        // 服务器时区为 UTC，规则解析的"当前时间"基准必须用北京时间（用户时区），
        // 否则"取最近过去时刻"类推断会整体偏移 8 小时
        var cnNow = ChinaTime.Now;
        var ruleItems = AiNoteRuleParser.ParseMulti(text, cnNow);
        var ruleHighConfidence = ruleItems.All(it => it.Confidence >= RuleFastPathThreshold);
        var shouldForceAi = AiNoteRuleParser.ShouldForceAi(text);

        List<AiNoteParseItem> items;
        // AI 失败降级原因：仅在"尝试调 AI 但失败"时赋值，供前端 Toast 提示与日志定位
        string? fallbackReason = null;
        if (!preferAi && !paidOverage && !shouldForceAi && ruleHighConfidence)
        {
            // 快速路径：规则置信度足够高且非复杂文本，直接返回，不调 AI
            // （积分抵扣放行的调用不走此路径：用户花了积分，必须给出 AI 结果）
            _logger.LogInformation("[AI-LOG] 规则快速命中 跳过AI Items={Count} MinConf={MinConf}",
                ruleItems.Count, ruleItems.Min(it => it.Confidence));
            items = ruleItems;
        }
        else
        {
            // 慢速路径：规则置信度不足、复杂文本、积分抵扣放行、或精准模式/强制 AI，调 AI 解析
            // （分支日志只保留决策要素，不重复记录用户原文，PII 控制见入口日志）
            if (preferAi)
                _logger.LogInformation("[AI-LOG] 精准模式/强制AI跳过规则快速路径 ParseMode={ParseMode} ForceAi={ForceAi}", parseMode, req.ForceAi);
            else if (paidOverage)
                _logger.LogInformation("[AI-LOG] 积分抵扣放行强制AI跳过规则快速路径");
            else if (shouldForceAi)
                _logger.LogInformation("[AI-LOG] 复杂文本强制AI跳过规则快速路径");
            try
            {
                items = await ParseByAiAsync(text, ct);
            }
            catch (Exception ex)
            {
                // AI 失败：用规则结果兜底，置信度下调
                fallbackReason = DescribeAiFailure(ex);
                _logger.LogWarning(ex, "[AI-LOG] AI 解析失败，降级到规则兜底 Reason={Reason}", fallbackReason);
                if (paidOverage)
                {
                    // 积分抵扣放行后 AI 调用失败：退还抵扣积分 + 回滚已强制递增的次数（best-effort），
                    // 避免出现"扣了积分却只拿到规则兜底结果"的部分消耗。
                    // 与 AiAnalysisService 的失败退还逻辑对齐。
                    _logger.LogInformation("[AI-LOG] 抵扣积分退还 | 用户={Uid} 退还积分={Points}", uid, MembershipConstants.AiNoteOveragePointsCost);
                    try { await _wallet.ChangeAsync(uid, MembershipConstants.AiNoteOveragePointsCost, ct); } catch { }
                    try { await _membership.DecrementAiNoteUsageAsync(uid, ct); } catch { }
                }
                items = ruleItems;
                foreach (var it in items)
                {
                    it.Confidence = 0.4;
                    it.Source = ParseSource.Rule;
                }
            }
        }

        // 时间后处理（前后端共用归一化 + 后端独有的继承/兜底）：
        // 1. 先用共用方法对所有非空 Time 做归一化 + 12 小时制歧义修正（基准传北京时间）
        // 2. 再处理无 Time 的记录：继承同批次前一条记录的 time；前面都无 time 时兜底为当前时间
        // 3. 补剂用药：用常见药品/补充剂标签库补全完整药剂名
        AiNoteRuleParser.NormalizeTimeFields(items, text, cnNow);

        var now = cnNow.ToString("yyyy-MM-dd HH:mm");
        string? lastTime = null; // 同批次已处理的最后一条非空 time（归一化后）
        foreach (var it in items)
        {
            if (string.IsNullOrEmpty(it.Time))
            {
                // 继承前一条记录的时间；若前面也无时间则用当前时间兜底
                it.Time = lastTime ?? now;
            }
            else
            {
                lastTime = it.Time;
            }
            // 补给用药：用常见药品/补充剂标签库补全完整药剂名
            if (it.RecordType == RecordType.Supplement)
            {
                it.Name = AiNoteRuleParser.ResolveSupplementName(it.Name, it.RecordSubType);
            }
        }

        _logger.LogInformation("[AI-LOG] 解析完成 Items={Count} FirstType={FirstType} FirstSubType={FirstSubType} Source={Source}",
            items.Count,
            items.FirstOrDefault()?.RecordType ?? "-",
            items.FirstOrDefault()?.RecordSubType ?? "-",
            items.FirstOrDefault()?.Source ?? "-");

        // 次数已在解析前原子递增，无需再单独计数

        return new AiNoteParseBatchResponse
        {
            Items = items,
            AiFallback = fallbackReason is not null,
            FallbackReason = fallbackReason,
        };
    }

    /// <summary>
    /// 把 AI 调用异常转换为面向用户的简短降级原因。
    /// 不返回上游原始报文（可能含 request id / 渠道信息），详情仅保留在服务端日志。
    /// </summary>
    private static string DescribeAiFailure(Exception ex)
    {
        var msg = ex.Message ?? string.Empty;
        if (msg.Contains("InternalServerError") || msg.Contains("BadGateway") || msg.Contains("ServiceUnavailable"))
            return "AI 服务暂时不可用";
        if (msg.Contains("Unauthorized") || msg.Contains("Forbidden"))
            return "AI 服务鉴权失败";
        if (msg.Contains("TooManyRequests"))
            return "AI 服务调用过于频繁";
        if (ex is TaskCanceledException || ex is TimeoutException)
            return "AI 服务响应超时";
        if (ex is HttpRequestException)
            return "AI 服务网络异常";
        return "AI 解析失败";
    }

    /// <summary>
    /// 规则快速路径的置信度阈值：所有条目 confidence ≥ 此值时跳过 AI 直接返回。
    /// 设为 0.6：覆盖喂奶/睡眠/尿布/体温等高置信度类型（规则解析器对这些类型的默认置信度）。
    /// 辅食/补给/异常等低置信度类型（0.5）会触发 AI 升级。
    /// </summary>
    private const double RuleFastPathThreshold = 0.6;

    private async Task<List<AiNoteParseItem>> ParseByAiAsync(string text, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        // prompt 里的当前时间必须是用户时区（北京时间）：
        // 服务器时区为 UTC，用 DateTime.Now 会给 LLM 错误的当前时间，误导其时间推断
        // （如用户晚上 8 点输入"6点半"，LLM 以为现在是中午 12:28，推断成早上 6:30）
        var prompt = SystemPrompt.Replace("{NowText}", ChinaTime.Now.ToString("yyyy-MM-dd HH:mm"));
        var (raw, _) = await _ai.ChatAsync(prompt, text, ct);
        sw.Stop();
        _logger.LogInformation("[AI-LOG] DeepSeek 调用成功 {Ms}ms respLen={Len}", sw.ElapsedMilliseconds, raw?.Length ?? 0);

        var json = ExtractJsonArray(raw ?? "");
        var items = JsonSerializer.Deserialize<List<AiNoteParseItem>>(json, JsonOpts)
            ?? throw new InvalidOperationException("AI 返回内容无法解析为列表");

        // 校验每条记录的 RecordType
        var valid = new List<AiNoteParseItem>(items.Count);
        foreach (var it in items)
        {
            if (string.IsNullOrEmpty(it.RecordType) || !RecordType.All.Contains(it.RecordType))
            {
                _logger.LogWarning("[AI-LOG] AI 返回的记录类型无效，已剔除：{RecordType}", it.RecordType);
                continue;
            }
            if (it.Confidence <= 0) it.Confidence = 0.8;
            it.Source = ParseSource.Ai;
            valid.Add(it);
        }
        if (valid.Count == 0)
            throw new InvalidOperationException("AI 返回的所有记录类型均无效");
        return valid;
    }

    /// <summary>从可能含 Markdown 包裹的文本中提取 JSON 数组段；兼容单对象返回。</summary>
    private static string ExtractJsonArray(string raw)
    {
        var s = raw.Trim();
        // 去除 ```json 或 ``` 包裹
        if (s.StartsWith("```"))
        {
            var firstNewline = s.IndexOf('\n');
            if (firstNewline > 0) s = s[(firstNewline + 1)..];
            var lastFence = s.LastIndexOf("```");
            if (lastFence >= 0) s = s[..lastFence];
            s = s.Trim();
        }

        // 优先找数组
        var arrStart = s.IndexOf('[');
        var arrEnd = s.LastIndexOf(']');
        if (arrStart >= 0 && arrEnd > arrStart)
            return s[arrStart..(arrEnd + 1)];

        // 兼容 LLM 返回单对象的情况：包裹成单元素数组
        var objStart = s.IndexOf('{');
        var objEnd = s.LastIndexOf('}');
        if (objStart >= 0 && objEnd > objStart)
            return "[" + s[objStart..(objEnd + 1)] + "]";

        return "[]";
    }

    /// <summary>
    /// 基于规则的多条解析：委托给共享层 AiNoteRuleParser。
    /// 保留公开方法以便单元测试和外部调用。
    /// </summary>
    public List<AiNoteParseItem> ParseByRulesMulti(string text, DateTime? now = null)
        => AiNoteRuleParser.ParseMulti(text, now);

    /// <summary>基于正则的降级解析：委托给共享层 AiNoteRuleParser。公开以便单元测试访问。</summary>
    public AiNoteParseItem ParseByRules(string text, DateTime? now = null)
        => AiNoteRuleParser.Parse(text, now);

    /// <summary>日志文本截断（参考 DeepSeekClient.TruncateForLog 做法）：PII 控制，超长截断加省略号。</summary>
    private static string TruncateForLog(string? s, int max)
    {
        if (string.IsNullOrEmpty(s)) return "(空)";
        return s.Length > max ? s[..max] + "…" : s;
    }
}
