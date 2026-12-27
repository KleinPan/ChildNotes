using System.Net.Http.Json;
using System.Text.Json;
using ChildNotes.Core.Dtos;
using ChildNotes.Shared.Constants;
using ChildNotes.Shared.Dtos;
using ChildNotes.Shared.Services;
using ChildNotes.Infrastructure.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace ChildNotes.Tests;

/// <summary>
/// AI 智能记解析测试：
/// - 规则降级解析：覆盖 50+ 条不同类型的事件记录（喂奶/亲喂/尿布/睡眠/体温/生长/用药）
/// - 多条切分：复合语句正确切分为多条记录
/// - 边界情况：特殊时间格式、模糊表述、空文本、过长文本
/// - 通过 DI 注入一个抛异常的 DeepSeekClient，强制走规则降级路径，保证测试稳定。
/// </summary>
public class AiNoteParseTests
{
    private static ApiFactory NewFactory() => new();

    private static async Task<HttpClient> NewAuthClientAsync(ApiFactory factory, string username)
    {
        var email = $"{username}@test.local";
        var client = factory.CreateClient();
        var resp = await client.PostAsJsonAsync("/api/auth/send-code", new SendCodeRequest { Email = email });
        resp.EnsureSuccessStatusCode();
        var code = factory.GetLastCode(email) ?? throw new InvalidOperationException($"未捕获到 {email} 的验证码");
        var verifyResp = await client.PostAsJsonAsync("/api/auth/verify-code",
            new VerifyCodeRequest { Email = email, Code = code });
        verifyResp.EnsureSuccessStatusCode();
        var body = await verifyResp.Content.ReadFromJsonAsync<JsonElement>();
        var token = body.GetProperty("data").GetProperty("accessToken").GetString()!;
        client.DefaultRequestHeaders.Authorization = new("Bearer", token);

        // 创建宝宝，让记录有归属
        await client.PostAsJsonAsync("/api/baby/add", new CreateBabyRequest
        {
            Name = "测试宝",
            Gender = "boy",
            BirthDate = new DateTime(2025, 1, 1),
        });
        return client;
    }

    // ===== 规则解析单元测试（不依赖 Web，直接 new AiNoteService）=====

    private static AiNoteService NewServiceWithFailingAi()
    {
        // 用一个会抛异常的 DeepSeekClient stub，强制走规则解析路径
        // 注：membership/current/wallet 仅在 ParseAsync 中使用，单元测试走 ParseByRulesMulti 不触达，传 null!
        var failingAi = new FailingDeepSeekClient();
        return new AiNoteService(failingAi, NullLogger<AiNoteService>.Instance, null!, null!, null!);
    }

    [Theory]
    [InlineData("喝了120ml奶", RecordType.Feed, FeedType.Bottle, 120)]
    [InlineData("刚才喝了90毫升", RecordType.Feed, FeedType.Bottle, 90)]
    [InlineData("吃了80ml母乳", RecordType.Feed, FeedType.Bottle, 80)]
    [InlineData("瓶喂150ml", RecordType.Feed, FeedType.Bottle, 150)]
    // 无单位写法（数字+奶粉/奶/母乳）——规则兜底的常见盲区
    [InlineData("16点20吃了40奶粉", RecordType.Feed, FeedType.Bottle, 40)]
    [InlineData("吃了40奶", RecordType.Feed, FeedType.Bottle, 40)]
    [InlineData("喝了50母乳", RecordType.Feed, FeedType.Bottle, 50)]
    [InlineData("60奶粉", RecordType.Feed, FeedType.Bottle, 60)]
    // 纯数字省略单位（育儿语境"喝+数字"默认指奶量 ml）
    [InlineData("喝了110", RecordType.Feed, FeedType.Bottle, 110)]
    [InlineData("3点喝了90", RecordType.Feed, FeedType.Bottle, 90)]
    [InlineData("喝100", RecordType.Feed, FeedType.Bottle, 100)]
    // "吃奶/喝奶 + 纯数字"（原 bug：被兜底成 activity）
    [InlineData("喝了奶110", RecordType.Feed, FeedType.Bottle, 110)]
    [InlineData("吃奶120", RecordType.Feed, FeedType.Bottle, 120)]
    [InlineData("吃奶，120", RecordType.Feed, FeedType.Bottle, 120)]
    [InlineData("19:30吃奶，120", RecordType.Feed, FeedType.Bottle, 120)]
    [InlineData("喝母乳，90", RecordType.Feed, FeedType.Bottle, 90)]
    public void RuleParse_FeedBottle_DetectsAmount(string text, string expectedType, string expectedSub, int expectedAmount)
    {
        var svc = NewServiceWithFailingAi();
        var items = svc.ParseByRulesMulti(text);
        var parsed = items[0];
        Assert.Equal(expectedType, parsed.RecordType);
        Assert.Equal(expectedSub, parsed.RecordSubType);
        Assert.Equal(expectedAmount, parsed.Amount);
    }

    [Fact]
    public void RuleParse_BareMilkAmountAfterComma_KeepsTimeAndAmount()
    {
        // "19:30吃奶，120"：逗号切分后奶量段不应丢失时间，且无单位纯数字应识别为瓶喂
        var svc = NewServiceWithFailingAi();
        var items = svc.ParseByRulesMulti("19:30吃奶，120", new DateTime(2026, 12, 27, 21, 0, 0));
        var parsed = Assert.Single(items);
        Assert.Equal(RecordType.Feed, parsed.RecordType);
        Assert.Equal(FeedType.Bottle, parsed.RecordSubType);
        Assert.Equal(120, parsed.Amount);
        Assert.Equal("19:30", parsed.Time);
    }

    [Theory]
    [InlineData("亲喂 左10分 右15分", 10, 15)]
    [InlineData("亲喂 左10分钟 右15分钟", 10, 15)]
    public void RuleParse_BreastFeed_DetectsDurations(string text, int left, int right)
    {
        var svc = NewServiceWithFailingAi();
        var items = svc.ParseByRulesMulti(text);
        var parsed = items[0];
        Assert.Equal(RecordType.Feed, parsed.RecordType);
        Assert.Equal(FeedType.Breast, parsed.RecordSubType);
        Assert.Equal(left, parsed.LeftDuration);
        Assert.Equal(right, parsed.RightDuration);
    }

    [Theory]
    [InlineData("换尿布 嘘嘘", DiaperType.Wet)]
    [InlineData("换尿布 便便", DiaperType.Dirty)]
    [InlineData("换尿布 又尿又拉", DiaperType.Both)]
    [InlineData("换尿布 干爽", DiaperType.Dry)]
    [InlineData("拉屎了", DiaperType.Dirty)]
    [InlineData("尿了", DiaperType.Wet)]
    // 大便扩展表述（原 bug：曾误识别为 supplement）
    [InlineData("拉了大便", DiaperType.Dirty)]
    [InlineData("大便了", DiaperType.Dirty)]
    [InlineData("拉了", DiaperType.Dirty)]
    [InlineData("臭臭", DiaperType.Dirty)]
    [InlineData("拉臭臭了", DiaperType.Dirty)]
    [InlineData("粑粑", DiaperType.Dirty)]
    [InlineData("拉臭", DiaperType.Dirty)]
    [InlineData("尿尿了", DiaperType.Wet)]
    [InlineData("小便了", DiaperType.Wet)]
    public void RuleParse_Diaper_DetectsSubType(string text, string expectedSub)
    {
        var svc = NewServiceWithFailingAi();
        var items = svc.ParseByRulesMulti(text);
        var parsed = items[0];
        Assert.Equal(RecordType.Diaper, parsed.RecordType);
        Assert.Equal(expectedSub, parsed.RecordSubType);
    }

    [Theory]
    [InlineData("睡了30分钟", 30)]
    [InlineData("小睡45分", 45)]
    public void RuleParse_Sleep_DetectsDuration(string text, int duration)
    {
        var svc = NewServiceWithFailingAi();
        var items = svc.ParseByRulesMulti(text);
        var parsed = items[0];
        Assert.Equal(RecordType.Sleep, parsed.RecordType);
        Assert.Equal(duration, parsed.Duration);
    }

    [Theory]
    [InlineData("体温37.5度", 37.5)]
    [InlineData("测了体温38.2℃", 38.2)]
    public void RuleParse_Temperature_DetectsValue(string text, decimal temp)
    {
        var svc = NewServiceWithFailingAi();
        var items = svc.ParseByRulesMulti(text);
        var parsed = items[0];
        Assert.Equal(RecordType.Temperature, parsed.RecordType);
        Assert.Equal(temp, parsed.Temperature);
    }

    [Fact]
    public void RuleParse_Growth_DetectsHeightWeight()
    {
        var svc = NewServiceWithFailingAi();
        var items = svc.ParseByRulesMulti("身高70cm 体重8.5kg");
        var parsed = items[0];
        Assert.Equal(RecordType.Growth, parsed.RecordType);
        Assert.Equal(70m, parsed.Height);
        Assert.Equal(8.5m, parsed.Weight);
    }

    // ===== supplement（用药/营养）规则降级测试 =====

    [Theory]
    [InlineData("8:17喝了半包保泰康颗粒", "medicine")]
    [InlineData("吃了1粒维D", "nutrition")]
    [InlineData("喝了5滴伊可新", "medicine")]
    [InlineData("吃了半包小儿氨酚黄那敏颗粒", "medicine")]
    [InlineData("服了10滴维D3", "nutrition")]
    [InlineData("吃了一勺益生菌", "nutrition")]
    public void RuleParse_Supplement_DetectsMedicineOrNutrition(string text, string expectedSub)
    {
        var svc = NewServiceWithFailingAi();
        var items = svc.ParseByRulesMulti(text);
        var parsed = items[0];
        Assert.Equal(RecordType.Supplement, parsed.RecordType);
        Assert.Equal(expectedSub, parsed.RecordSubType);
        Assert.True(parsed.Confidence > 0, "supplement 置信度应为正数");
    }

    [Fact]
    public void RuleParse_Water_ExtractsAmount()
    {
        var svc = NewServiceWithFailingAi();
        var items = svc.ParseByRulesMulti("喝了10ml水");
        var parsed = items[0];
        Assert.Equal(RecordType.Water, parsed.RecordType);
        Assert.Equal(10, parsed.Amount);
        Assert.Contains("喝水", parsed.Summary ?? "");
    }

    [Fact]
    public void RuleParse_Water_SupportsChineseUnit()
    {
        var svc = NewServiceWithFailingAi();
        var items = svc.ParseByRulesMulti("喝了5毫升水");
        var parsed = items[0];
        Assert.Equal(RecordType.Water, parsed.RecordType);
        Assert.Equal(5, parsed.Amount);
    }

    [Fact]
    public void RuleParse_Supplement_PreservesName()
    {
        var svc = NewServiceWithFailingAi();
        var items = svc.ParseByRulesMulti("8:17喝了半包保泰康颗粒");
        var parsed = items[0];
        Assert.Equal(RecordType.Supplement, parsed.RecordType);
        // 药品名称应被提取到 Name 字段（结构化），剂量拆分为 Dose + DoseUnit
        Assert.Contains("保泰康", parsed.Name ?? "");
        Assert.Equal("0.5", parsed.Dose);
        Assert.Equal("包", parsed.DoseUnit);
    }

    [Fact]
    public void RuleParse_Supplement_StripsTimePeriodWord()
    {
        var svc = NewServiceWithFailingAi();
        // "早上8:17吃了半包宝泰康颗粒" - "早上"时段词应被去除，不应残留到 Name/Dose/Summary
        var items = svc.ParseByRulesMulti("早上8:17吃了半包宝泰康颗粒");
        var parsed = items[0];
        Assert.Equal(RecordType.Supplement, parsed.RecordType);
        Assert.Contains("宝泰康", parsed.Name ?? "");
        Assert.Equal("0.5", parsed.Dose);
        Assert.Equal("包", parsed.DoseUnit);
        // 不应残留"早上"
        Assert.DoesNotContain("早上", parsed.Name ?? "");
        Assert.DoesNotContain("早上", parsed.Summary ?? "");
    }

    [Fact]
    public void RuleParse_Supplement_NotMistakenAsFeed()
    {
        var svc = NewServiceWithFailingAi();
        // "喝了半包保泰康颗粒" 含"喝"字但不应被误判为喂奶
        var items = svc.ParseByRulesMulti("喝了半包保泰康颗粒");
        var parsed = items[0];
        Assert.Equal(RecordType.Supplement, parsed.RecordType);
        Assert.NotEqual(RecordType.Feed, parsed.RecordType);
    }

    // ===== 多条切分测试 =====

    [Fact]
    public void RuleParseMulti_CompositeSentence_SplitsIntoMultipleRecords()
    {
        var svc = NewServiceWithFailingAi();
        // "11点半睡到12点40，吃了130奶粉，喝10ml水" 应切分为 3 条
        var items = svc.ParseByRulesMulti("11点半睡到12点40，吃了130奶粉，喝10ml水");
        Assert.True(items.Count >= 3, $"应切分为至少 3 条，实际 {items.Count}");

        // 第一条应为 sleep
        Assert.Equal(RecordType.Sleep, items[0].RecordType);
        // "11点半睡到12点40" 时长应为 70 分钟
        Assert.Equal(70, items[0].Duration);

        // 第二条应为 feed（130ml 奶粉）
        var feeds = items.Where(i => i.RecordType == RecordType.Feed).ToList();
        Assert.True(feeds.Count >= 1, "应至少识别出 1 条喂奶记录");

        // 应有 water 类型（10ml 水）
        var waters = items.Where(i => i.RecordType == RecordType.Water).ToList();
        Assert.True(waters.Count >= 1, "应识别出 1 条喝水记录");
        Assert.Equal(10, waters[0].Amount);
    }

    /// <summary>
    /// 回归测试：模糊量词"X多"+复合句（喂奶+喝水）应正确解析为 feed+water 两条，
    /// 不丢失 water 记录，feed amount 取 X（如"110多"→110）。
    /// 原始 bug：规则降级路径下 IsWaterLike 整体判定为 water，丢失 feed 记录；
    /// 且 FeedAmountRegex 不支持"X多"模糊量词。
    /// </summary>
    [Fact]
    public void RuleParseMulti_FuzzyAmountFeedAndWater_SplitsInto2Records()
    {
        var svc = NewServiceWithFailingAi();
        // "2:20喝了110多奶粉和10ml水" 应解析出 feed(110) + water(10) 两条
        // 传入固定上午时间，让无时段词的"2:20"按"最近的过去时刻"算法稳定解析为 AM（02:20）
        var items = svc.ParseByRulesMulti("2:20喝了110多奶粉和10ml水", new DateTime(2026, 7, 13, 10, 0, 0));
        Assert.True(items.Count >= 2, $"应解析出至少 2 条，实际 {items.Count}");

        var feeds = items.Where(i => i.RecordType == RecordType.Feed).ToList();
        Assert.True(feeds.Count >= 1, "应识别出 1 条喂奶记录");
        Assert.Equal(110, feeds[0].Amount);
        Assert.Equal(FeedType.Bottle, feeds[0].RecordSubType);
        Assert.Equal("02:20", feeds[0].Time);

        var waters = items.Where(i => i.RecordType == RecordType.Water).ToList();
        Assert.True(waters.Count >= 1, "应识别出 1 条喝水记录");
        Assert.Equal(10, waters[0].Amount);
    }

    /// <summary>
    /// 回归测试：纯模糊量词喂奶"110多奶粉"应解析为 feed，amount=110，不被"多"字阻断。
    /// </summary>
    [Theory]
    [InlineData("110多奶粉", 110)]
    [InlineData("喝了110多奶粉", 110)]
    [InlineData("吃了90多奶粉", 90)]
    public void RuleParse_FuzzyAmountFeed_DetectsAmount(string text, int expectedAmount)
    {
        var svc = NewServiceWithFailingAi();
        var items = svc.ParseByRulesMulti(text);
        var parsed = items[0];
        Assert.Equal(RecordType.Feed, parsed.RecordType);
        Assert.Equal(FeedType.Bottle, parsed.RecordSubType);
        Assert.Equal(expectedAmount, parsed.Amount);
    }

    [Fact]
    public void RuleParseMulti_DiaperThenSleep_SplitsInto2Records()
    {
        var svc = NewServiceWithFailingAi();
        var items = svc.ParseByRulesMulti("换了尿布便便，然后睡了30分钟");
        Assert.Equal(2, items.Count);
        Assert.Equal(RecordType.Diaper, items[0].RecordType);
        Assert.Equal(DiaperType.Dirty, items[0].RecordSubType);
        Assert.Equal(RecordType.Sleep, items[1].RecordType);
        Assert.Equal(30, items[1].Duration);
    }

    [Fact]
    public void RuleParseMulti_BreastThenBottle_SplitsInto2Records()
    {
        var svc = NewServiceWithFailingAi();
        var items = svc.ParseByRulesMulti("亲喂左10右15分，又喝了50ml奶粉");
        Assert.Equal(2, items.Count);
        Assert.Equal(RecordType.Feed, items[0].RecordType);
        Assert.Equal(FeedType.Breast, items[0].RecordSubType);
        Assert.Equal(10, items[0].LeftDuration);
        Assert.Equal(15, items[0].RightDuration);
        Assert.Equal(RecordType.Feed, items[1].RecordType);
        Assert.Equal(FeedType.Bottle, items[1].RecordSubType);
        Assert.Equal(50, items[1].Amount);
    }

    [Fact]
    public void RuleParseMulti_SingleEventNotSplit()
    {
        var svc = NewServiceWithFailingAi();
        // "11点半睡到12点40" 是单个睡眠事件，"到"不应触发切分
        var items = svc.ParseByRulesMulti("11点半睡到12点40");
        Assert.Single(items);
        Assert.Equal(RecordType.Sleep, items[0].RecordType);
        Assert.Equal(70, items[0].Duration);
    }

    [Fact]
    public void RuleParseMulti_SleepRange_CalculatesDuration()
    {
        var svc = NewServiceWithFailingAi();
        // "11点半睡到12点40" 应计算出 70 分钟时长
        var items = svc.ParseByRulesMulti("11点半睡到12点40");
        Assert.Single(items);
        Assert.Equal(RecordType.Sleep, items[0].RecordType);
        Assert.Equal(70, items[0].Duration);
        Assert.Equal("11:30", items[0].Time);
    }

    // ===== 睡眠后喂奶/喝水/补剂 时间继承测试 =====

    /// <summary>
    /// "睡到X点，喝了奶" 复合句：喂奶记录无显式时间时，应继承睡眠 EndTime 作为时间。
    /// 语义：醒来后喝奶的时间 ≈ 睡眠结束时间。
    /// </summary>
    [Fact]
    public void RuleParseMulti_SleepThenFeed_InheritsSleepEndTime()
    {
        var svc = NewServiceWithFailingAi();
        var items = svc.ParseByRulesMulti("11点半睡到12点40，喝了90ml奶");
        Assert.True(items.Count >= 2, $"应至少解析出 2 条，实际 {items.Count}");

        // 第一条：睡眠 11:30 ~ 12:40
        Assert.Equal(RecordType.Sleep, items[0].RecordType);
        Assert.Equal("11:30", items[0].Time);
        Assert.Equal("12:40", items[0].EndTime);

        // 第二条：喂奶，时间应继承睡眠 EndTime = "12:40"
        Assert.Equal(RecordType.Feed, items[1].RecordType);
        Assert.Equal(90, items[1].Amount);
        Assert.Equal("12:40", items[1].Time);
    }

    /// <summary>
    /// "睡到X点，喝水" 复合句：喝水记录应继承睡眠 EndTime。
    /// </summary>
    [Fact]
    public void RuleParseMulti_SleepThenWater_InheritsSleepEndTime()
    {
        var svc = NewServiceWithFailingAi();
        var items = svc.ParseByRulesMulti("11点半睡到12点40，喝了10ml水");
        Assert.True(items.Count >= 2, $"应至少解析出 2 条，实际 {items.Count}");

        Assert.Equal(RecordType.Sleep, items[0].RecordType);
        Assert.Equal("12:40", items[0].EndTime);

        Assert.Equal(RecordType.Water, items[1].RecordType);
        Assert.Equal(10, items[1].Amount);
        Assert.Equal("12:40", items[1].Time);
    }

    /// <summary>
    /// "睡到X点，吃补剂" 复合句：补剂记录应继承睡眠 EndTime。
    /// </summary>
    [Fact]
    public void RuleParseMulti_SleepThenSupplement_InheritsSleepEndTime()
    {
        var svc = NewServiceWithFailingAi();
        var items = svc.ParseByRulesMulti("11点半睡到12点40，吃了维生素D3");
        Assert.True(items.Count >= 2, $"应至少解析出 2 条，实际 {items.Count}");

        Assert.Equal(RecordType.Sleep, items[0].RecordType);
        Assert.Equal("12:40", items[0].EndTime);

        Assert.Equal(RecordType.Supplement, items[1].RecordType);
        Assert.Equal("12:40", items[1].Time);
    }

    /// <summary>
    /// "睡到X点，拉了" 复合句：尿布记录不应继承睡眠 EndTime（仅限 Feed/Water/Supplement）。
    /// </summary>
    [Fact]
    public void RuleParseMulti_SleepThenDiaper_DoesNotInheritTime()
    {
        var svc = NewServiceWithFailingAi();
        var items = svc.ParseByRulesMulti("11点半睡到12点40，拉了");
        Assert.True(items.Count >= 2, $"应至少解析出 2 条，实际 {items.Count}");

        Assert.Equal(RecordType.Sleep, items[0].RecordType);
        Assert.Equal("12:40", items[0].EndTime);

        // 尿布记录不在继承白名单内，时间应为 null（而非 12:40）
        Assert.Equal(RecordType.Diaper, items[1].RecordType);
        Assert.Null(items[1].Time);
    }

    /// <summary>
    /// 时间继承不应跨事件链式传递：睡眠 → 喂奶 → 换尿布，
    /// 尿布记录不应继承喂奶的时间（喂奶时间来自睡眠，但尿布不应再从喂奶继承）。
    /// </summary>
    [Fact]
    public void RuleParseMulti_SleepFeedDiaper_NoChainedInheritance()
    {
        var svc = NewServiceWithFailingAi();
        var items = svc.ParseByRulesMulti("11点半睡到12点40，喝了90ml奶，换尿布");
        Assert.True(items.Count >= 3, $"应至少解析出 3 条，实际 {items.Count}");

        // 第一条：睡眠 12:40 结束
        Assert.Equal(RecordType.Sleep, items[0].RecordType);
        Assert.Equal("12:40", items[0].EndTime);

        // 第二条：喂奶继承睡眠 EndTime
        Assert.Equal(RecordType.Feed, items[1].RecordType);
        Assert.Equal("12:40", items[1].Time);

        // 第三条：尿布不继承（不在此前段睡眠的紧邻后继，且尿布不在白名单）
        Assert.Equal(RecordType.Diaper, items[2].RecordType);
        Assert.Null(items[2].Time);
    }

    // ===== 结构化复合句 + 辅食 foodName 提取测试 =====

    /// <summary>
    /// "9点50左右吃一个鸡蛋羹和小半碗稀饭，10点10分喝100奶" 是结构化复合句
    /// （含2个时间点+2个事件关键词），ShouldForceAi 应返回 false，让规则快速路径处理。
    /// </summary>
    [Fact]
    public void ShouldForceAi_StructuredCompoundSentence_ReturnsFalse()
    {
        Assert.False(AiNoteRuleParser.ShouldForceAi("9点50左右吃一个鸡蛋羹和小半碗稀饭，10点10分喝100奶"));
    }

    /// <summary>
    /// 结构化复合句应解析出 2 条记录：辅食 + 喂奶。
    /// 验证规则对"时间+事件"并列结构的正确切分和解析。
    /// </summary>
    [Fact]
    public void RuleParseMulti_StructuredCompound_ParsesBothEvents()
    {
        var svc = NewServiceWithFailingAi();
        // 传入固定上午时间，让"9点50"/"10点10分"按"最近的过去时刻"算法稳定解析为 AM，
        // 避免测试在晚间运行时（now > 21:50）被解析为 21:50 导致时间敏感失败
        var items = svc.ParseByRulesMulti("9点50左右吃一个鸡蛋羹和小半碗稀饭，10点10分喝100奶", new DateTime(2026, 8, 26, 10, 0, 0));
        Assert.True(items.Count >= 2, $"应解析出 2 条，实际 {items.Count}");

        // 第一条：辅食，时间 09:50，foodName 应为"鸡蛋羹、稀饭"（无左右/个/小残留）
        Assert.Equal(RecordType.Complementary, items[0].RecordType);
        Assert.Equal("09:50", items[0].Time);
        Assert.Equal("鸡蛋羹、稀饭", items[0].FoodName);

        // 第二条：喂奶，时间 10:10，奶量 100
        Assert.Equal(RecordType.Feed, items[1].RecordType);
        Assert.Equal("10:10", items[1].Time);
        Assert.Equal(100, items[1].Amount);
    }

    // ===== "同时"连接词时间继承测试 =====

    /// <summary>
    /// "12点睡到3点35，然后吃了145奶，同时大便一次" 应解析 3 条：
    /// 睡眠 12:00-15:35、喂奶 15:35/145、大便 15:35（"同时"继承喂奶时间）。
    /// </summary>
    [Fact]
    public void RuleParseMulti_SleepFeedDiaperSameTime_InheritsBySameAs()
    {
        var svc = NewServiceWithFailingAi();
        var items = svc.ParseByRulesMulti("12点睡到3点35，然后吃了145奶，同时大便一次");
        Assert.True(items.Count >= 3, $"应解析出 3 条，实际 {items.Count}");

        // 第一条：睡眠 12:00-15:35（EndTime 歧义修正：3 < 12 → 同天下午 15:35，时长 3.5h 合理）
        Assert.Equal(RecordType.Sleep, items[0].RecordType);
        Assert.Equal("12:00", items[0].StartTime);
        Assert.Equal("15:35", items[0].EndTime);

        // 第二条：喂奶 15:35, 145（睡眠 EndTime 继承）
        Assert.Equal(RecordType.Feed, items[1].RecordType);
        Assert.Equal("15:35", items[1].Time);
        Assert.Equal(145, items[1].Amount);

        // 第三条：大便 15:35（"同时"继承喂奶时间）
        Assert.Equal(RecordType.Diaper, items[2].RecordType);
        Assert.Equal("15:35", items[2].Time);
    }

    /// <summary>
    /// 睡眠时间歧义修正：EndTime &lt; StartTime 时选时长更短的解释。
    /// "12点睡到3点35" → 同天下午 15:35（3.5h 合理），而非跨天凌晨 03:35（15.5h 不合理）。
    /// "23点睡到2点" → 跨天凌晨 02:00（3h 合理），而非同天下午 14:00（15h 不合理）。
    /// </summary>
    [Theory]
    [InlineData("12点睡到3点35", "12:00", "15:35")]  // 同天下午（时长短）
    [InlineData("23点睡到2点", "23:00", "02:00")]    // 跨天凌晨（同天下午 15h 不合理）
    [InlineData("11点睡到1点", "11:00", "13:00")]    // 同天下午（2h 合理 vs 14h 不合理）
    [InlineData("1点睡到3点", "01:00", "03:00")]     // 同天凌晨（EndHour > StartHour，不修正）
    public void RuleParse_SleepRange_AmbiguityResolution(string text, string expectedStart, string expectedEnd)
    {
        var svc = NewServiceWithFailingAi();
        var items = svc.ParseByRulesMulti(text);
        Assert.True(items.Count >= 1);
        Assert.Equal(RecordType.Sleep, items[0].RecordType);
        Assert.Equal(expectedStart, items[0].StartTime);
        Assert.Equal(expectedEnd, items[0].EndTime);
    }

    // ===== ShouldForceAi 复杂文本启发式测试 =====

    /// <summary>
    /// 复杂文本（长文本或多逗号）应触发 ShouldForceAi=true，让后端跳过规则快速路径走 AI。
    /// 避免规则解析把描述性尾句/感慨语污染到结构化字段。
    /// </summary>
    [Theory]
    [InlineData("17点20吃的米粉，菠菜，肝粉，肉泥，核桃油，今天吃的多")] // 用户实际反馈案例
    [InlineData("11点吃米粉，肝粉，肉泥，核桃油，香蕉，苹果，今天吃得多")] // 多逗号+描述尾句
    [InlineData("早上8点喝了120ml奶粉，换了尿布，大便黄绿色，有点稀，精神还好")] // 多事件+描述
    [InlineData("今天宝宝状态不错，上午玩了很久，下午睡了两个小时，吃奶也正常")] // 长描述文本
    public void ShouldForceAi_ComplexText_ReturnsTrue(string text)
    {
        Assert.True(AiNoteRuleParser.ShouldForceAi(text), $"复杂文本应触发强制AI：{text}");
    }

    /// <summary>
    /// 简单文本不应触发 ShouldForceAi，仍走规则快速路径。
    /// </summary>
    [Theory]
    [InlineData("喝了120ml奶")]
    [InlineData("换尿布")]
    [InlineData("睡了30分钟")]
    [InlineData("11点吃米粉，肝粉，肉泥")] // 2个逗号，未达3个阈值
    [InlineData("8:30喝90ml奶粉")]
    public void ShouldForceAi_SimpleText_ReturnsFalse(string text)
    {
        Assert.False(AiNoteRuleParser.ShouldForceAi(text), $"简单文本不应触发强制AI：{text}");
    }

    /// <summary>
    /// 回归测试：辅食多食材+描述尾句场景，规则解析的 foodName 不应被时间数字/描述语污染。
    /// 即使触发 ShouldForceAi 走 AI，AI 失败降级时规则结果也不能脏（避免 foodName 出现"20的"或"的多"）。
    /// </summary>
    [Fact]
    public void RuleParse_ComplementaryFood_StripsTimeDigitsAndDescriptiveTail()
    {
        var svc = NewServiceWithFailingAi();
        var items = svc.ParseByRulesMulti("17点20吃的米粉，菠菜，肝粉，肉泥，核桃油，今天吃的多");
        var parsed = items[0];
        Assert.Equal(RecordType.Complementary, parsed.RecordType);
        var foodName = parsed.FoodName ?? "";
        // 不应残留时间数字"20"
        Assert.DoesNotContain("20", foodName);
        // 不应残留"的"字
        Assert.DoesNotContain("的", foodName);
        // 不应残留"多"字（描述尾句）
        Assert.DoesNotContain("多", foodName);
        // 应包含核心食材名
        Assert.Contains("米粉", foodName);
        Assert.Contains("菠菜", foodName);
        Assert.Contains("肝粉", foodName);
        Assert.Contains("肉泥", foodName);
        Assert.Contains("核桃油", foodName);
    }

    [Theory]
    [InlineData("14点30分喝了120ml奶", "14:30")]
    [InlineData("3:00吃了奶", "03:00")]
    [InlineData("晚上8点睡觉", "20:00")]
    [InlineData("10点换尿布", "10:00")]
    public void RuleParse_Time_IsExtracted(string text, string expectedTime)
    {
        var svc = NewServiceWithFailingAi();
        // 传入固定上午时间，让无时段词的"3:00"按"最近的过去时刻"算法稳定解析为 AM（03:00）
        var items = svc.ParseByRulesMulti(text, new DateTime(2026, 7, 13, 10, 0, 0));
        var parsed = items[0];
        Assert.Equal(expectedTime, parsed.Time);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Integration_EmptyText_Returns400(string text)
    {
        using var factory = NewFactory();
        var client = await NewAuthClientAsync(factory, "user_ai_empty_" + Guid.NewGuid().ToString("N")[..6]);
        var resp = await client.PostAsJsonAsync("/api/smart-analysis/parse-note", new AiNoteParseRequest { Text = text });
        var body = await resp.Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(resp.IsSuccessStatusCode);
        Assert.NotEqual("000000", body.GetProperty("state").GetString());
    }

    [Fact]
    public async Task Integration_OverlongText_Returns400()
    {
        using var factory = NewFactory();
        var client = await NewAuthClientAsync(factory, "user_ai_long_" + Guid.NewGuid().ToString("N")[..6]);
        var resp = await client.PostAsJsonAsync("/api/smart-analysis/parse-note",
            new AiNoteParseRequest { Text = new string('一', 600) });
        Assert.False(resp.IsSuccessStatusCode);
    }

    [Fact]
    public async Task Integration_Unauthenticated_Returns401()
    {
        using var factory = NewFactory();
        var client = factory.CreateClient();
        var resp = await client.PostAsJsonAsync("/api/smart-analysis/parse-note",
            new AiNoteParseRequest { Text = "测试" });
        Assert.Equal(System.Net.HttpStatusCode.Unauthorized, resp.StatusCode);
    }

    [Fact]
    public async Task Integration_ValidText_ReturnsBatchResponse()
    {
        using var factory = NewFactory();
        var client = await NewAuthClientAsync(factory, "user_ai_ok_" + Guid.NewGuid().ToString("N")[..6]);
        var resp = await client.PostAsJsonAsync("/api/smart-analysis/parse-note",
            new AiNoteParseRequest { Text = "喝了120ml奶" });
        resp.EnsureSuccessStatusCode();
        var body = await resp.Content.ReadFromJsonAsync<JsonElement>();
        // 新协议返回 { state, data: { items: [...] }, msg }
        var data = body.GetProperty("data");
        Assert.True(data.TryGetProperty("items", out var items), "响应应包含 data.items 字段");
        Assert.True(items.GetArrayLength() >= 1, "应至少解析出 1 条记录");
    }

    /// <summary>
    /// 覆盖 50+ 条不同类型的事件记录，验证规则解析在 AI 不可用时仍能给出合理结果。
    /// </summary>
    [Theory]
    [InlineData("喝了30ml奶")]
    [InlineData("喝了50ml奶")]
    [InlineData("喝了60ml奶")]
    [InlineData("喝了80ml奶")]
    [InlineData("喝了90ml奶")]
    [InlineData("喝了100ml奶")]
    [InlineData("喝了120ml奶")]
    [InlineData("喝了150ml奶")]
    [InlineData("喝了180ml奶")]
    [InlineData("喝了200ml奶")]
    [InlineData("吃了210ml奶粉")]
    [InlineData("瓶喂240ml")]
    [InlineData("亲喂 左5分 右5分")]
    [InlineData("亲喂 左10分 右10分")]
    [InlineData("亲喂 左15分 右20分")]
    [InlineData("亲喂 左20分 右15分")]
    [InlineData("换尿布 嘘嘘")]
    [InlineData("换尿布 便便")]
    [InlineData("换尿布 又尿又拉")]
    [InlineData("换尿布 干爽")]
    [InlineData("尿了")]
    [InlineData("拉屎了")]
    [InlineData("拉屎加尿")]
    [InlineData("换尿布 嘘嘘多")]
    [InlineData("换尿布 软便")]
    [InlineData("睡了30分钟")]
    [InlineData("睡了45分钟")]
    [InlineData("睡了60分钟")]
    [InlineData("睡了1小时30分钟")]
    [InlineData("小睡20分")]
    [InlineData("入睡40分")]
    [InlineData("体温36.5度")]
    [InlineData("体温37.0度")]
    [InlineData("体温37.5度")]
    [InlineData("体温38.0度")]
    [InlineData("体温38.5度")]
    [InlineData("体温39.0度")]
    [InlineData("测了体温37.8℃")]
    [InlineData("身高65cm 体重7.0kg")]
    [InlineData("身高70cm 体重8.5kg")]
    [InlineData("身高75cm 体重9.5kg")]
    [InlineData("身高80cm 体重10.5kg")]
    [InlineData("14点喝了120ml奶")]
    [InlineData("15:30换尿布")]
    [InlineData("晚上8点睡觉")]
    [InlineData("凌晨2点喝了100ml奶")]
    [InlineData("中午12点测了体温37.2℃")]
    [InlineData("早上6点换了尿布 便便")]
    [InlineData("上午9点亲喂 左10分 右15分")]
    [InlineData("下午3点小睡40分钟")]
    [InlineData("晚上10点喝了180ml奶")]
    [InlineData("吃了半包保泰康颗粒")]
    [InlineData("吃了1粒维D")]
    [InlineData("喝了5滴伊可新")]
    public void RuleParse_BulkCases_ProducesValidRecordType(string text)
    {
        var svc = NewServiceWithFailingAi();
        var items = svc.ParseByRulesMulti(text);
        var parsed = items[0];
        Assert.True(RecordType.All.Contains(parsed.RecordType),
            $"未识别出有效记录类型，输入：{text}，实际：{parsed.RecordType}");
        Assert.True(parsed.Confidence > 0, $"置信度应为正数，输入：{text}");
    }

    [Fact]
    public void RuleParse_AmbiguousFallback_DoesNotThrow()
    {
        var svc = NewServiceWithFailingAi();
        // 极度模糊的输入应降级到 activity 兜底
        var items = svc.ParseByRulesMulti("今天发生了一些事情");
        var parsed = items[0];
        Assert.Equal(RecordType.Activity, parsed.RecordType);
        Assert.True(parsed.Confidence < 0.5);
    }

    [Fact]
    public void RuleParse_SpecialTimeFormats()
    {
        var svc = NewServiceWithFailingAi();
        // 传入固定上午时间，让无时段词的"3:00"按"最近的过去时刻"算法稳定解析为 AM（03:00）
        var fixedNow = new DateTime(2026, 7, 13, 10, 0, 0);
        // 12 小时制模糊表述仍应被识别为时间
        var items1 = svc.ParseByRulesMulti("14点30分喝了120ml奶", fixedNow);
        Assert.Equal("14:30", items1[0].Time);

        var items2 = svc.ParseByRulesMulti("3:00吃了奶", fixedNow);
        Assert.Equal("03:00", items2[0].Time);

        // 没有时间表述时应返回 null（后端取当前时间）
        var items3 = svc.ParseByRulesMulti("喝了120ml奶", fixedNow);
        Assert.Null(items3[0].Time);
    }

    /// <summary>Stub：所有调用均抛异常，模拟 AI 服务不可用。</summary>
    private sealed class FailingDeepSeekClient : ChildNotes.Infrastructure.External.DeepSeekClient
    {
        public FailingDeepSeekClient() : base(
            new HttpClient(),
            Microsoft.Extensions.Options.Options.Create(new ChildNotes.Core.Config.DeepSeekOptions { ApiKey = "stub" }),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<ChildNotes.Infrastructure.External.DeepSeekClient>.Instance)
        { }

        public override Task<(string text, string model)> ChatAsync(string systemPrompt, string userMessage, CancellationToken ct = default)
            => throw new InvalidOperationException("AI service stubbed out for tests");
    }

    /// <summary>
    /// 时间解析：显式 PM 时段词 + 1~11 点 → +12 转 24 小时制
    /// </summary>
    [Theory]
    [InlineData("下午5点吃了奶", 17, 0)]
    [InlineData("晚上8点睡觉", 20, 0)]
    [InlineData("傍晚6点半吃奶", 18, 30)]
    [InlineData("夜里3点醒了", 15, 0)]
    [InlineData("夜晚9点睡", 21, 0)]
    public void ExtractTime_ExplicitPm_Adds12(string text, int expectedHour, int expectedMinute)
    {
        var time = AiNoteRuleParser.ExtractTime(text);
        Assert.NotNull(time);
        // ExtractTime 可能返回 "HH:mm" 或 "yyyy-MM-dd HH:mm"，取末尾 5 位
        var hhMm = time!.Length >= 5 ? time.Substring(time.Length - 5) : time;
        Assert.Equal($"{expectedHour:D2}:{expectedMinute:D2}", hhMm);
    }

    /// <summary>
    /// 时间解析：显式 AM 时段词 → 保持 AM（不加 12）
    /// </summary>
    [Theory]
    [InlineData("上午5点吃了奶", 5, 0)]
    [InlineData("早上8点睡觉", 8, 0)]
    [InlineData("凌晨3点醒了", 3, 0)]
    [InlineData("清晨6点半吃奶", 6, 30)]
    public void ExtractTime_ExplicitAm_KeepsAm(string text, int expectedHour, int expectedMinute)
    {
        var time = AiNoteRuleParser.ExtractTime(text);
        Assert.NotNull(time);
        var hhMm = time!.Length >= 5 ? time.Substring(time.Length - 5) : time;
        Assert.Equal($"{expectedHour:D2}:{expectedMinute:D2}", hhMm);
    }

    /// <summary>
    /// 时间解析：无时段词时取最近的过去时刻
    /// 算法：计算 AM 候选（baseHour:00）和 PM 候选（baseHour+12:00），
    /// 选择 <= 当前时间且最接近的；若都 > 当前时间，取 AM。
    /// </summary>
    [Theory]
    [InlineData("5点吃了奶", 5, 0)]  // 小时数 5 < 12，触发 12 小时制推断
    [InlineData("8点半睡觉", 8, 30)]
    [InlineData("10点吃奶", 10, 0)]
    public void ExtractTime_NoPeriodWord_PicksNearestPast(string text, int baseHour, int baseMinute)
    {
        var time = AiNoteRuleParser.ExtractTime(text);
        Assert.NotNull(time);
        var hhMm = time!.Length >= 5 ? time.Substring(time.Length - 5) : time;
        var parts = hhMm.Split(':');
        var hh = int.Parse(parts[0]);
        var mm = int.Parse(parts[1]);

        // 推断规则：取 AM/PM 候选中 <= now 且最近的；都 > now 则取 AM
        var now = DateTime.Now;
        var amCandidate = new DateTime(now.Year, now.Month, now.Day, baseHour, baseMinute, 0);
        var pmCandidate = new DateTime(now.Year, now.Month, now.Day, baseHour + 12, baseMinute, 0);
        int expectedHour;
        if (pmCandidate <= now && (amCandidate > now || pmCandidate > amCandidate))
            expectedHour = baseHour + 12; // PM 候选更近且已过去
        else
            expectedHour = baseHour; // 取 AM
        Assert.Equal(expectedHour, hh);
        Assert.Equal(baseMinute, mm);
    }

    /// <summary>
    /// 时间解析：12~23 点的表述不触发 12 小时制推断（已是 24 小时制）
    /// </summary>
    [Theory]
    [InlineData("13点吃奶", 13, 0)]
    [InlineData("14点半睡觉", 14, 30)]
    [InlineData("23点醒了", 23, 0)]
    public void ExtractTime_24HourFormat_NoInference(string text, int expectedHour, int expectedMinute)
    {
        var time = AiNoteRuleParser.ExtractTime(text);
        Assert.NotNull(time);
        var hhMm = time!.Length >= 5 ? time.Substring(time.Length - 5) : time;
        Assert.Equal($"{expectedHour:D2}:{expectedMinute:D2}", hhMm);
    }

    /// <summary>
    /// NormalizeAmbiguousTime：无时段词时对 LLM 返回的 12 小时制时间做后处理
    /// </summary>
    [Theory]
    [InlineData("14:00", "2点喝了奶粉", 2, 0)]   // LLM 返回 14:00，但应修正为最近的过去时刻
    [InlineData("02:00", "2点喝了奶粉", 2, 0)]   // LLM 返回 02:00，也应经过算法判断
    [InlineData("05:30", "5点半吃了奶", 5, 30)]
    public void NormalizeAmbiguousTime_NoPeriodWord_PicksNearestPast(string llmTime, string originalText, int baseHour, int baseMinute)
    {
        var result = AiNoteRuleParser.NormalizeAmbiguousTime(llmTime, originalText);
        // 验证结果符合"取最近过去时刻"算法
        var now = DateTime.Now;
        var amCandidate = new DateTime(now.Year, now.Month, now.Day, baseHour, baseMinute, 0);
        var pmCandidate = new DateTime(now.Year, now.Month, now.Day, baseHour + 12, baseMinute, 0);
        DateTime expected;
        if (pmCandidate <= now && (amCandidate > now || pmCandidate > amCandidate))
            expected = pmCandidate;
        else
            expected = amCandidate;
        Assert.Equal(expected.ToString("yyyy-MM-dd HH:mm"), result);
    }

    /// <summary>
    /// NormalizeAmbiguousTime：含显式时段词时不干预，原样返回（不归一化）
    /// </summary>
    [Theory]
    [InlineData("14:00", "下午2点喝了奶粉")]   // 显式 PM，不干预
    [InlineData("02:00", "凌晨2点喝了奶粉")]   // 显式 AM，不干预
    [InlineData("17:00", "下午5点吃了奶")]
    [InlineData("08:00", "早上8点睡觉")]
    public void NormalizeAmbiguousTime_ExplicitPeriod_NoChange(string llmTime, string originalText)
    {
        var result = AiNoteRuleParser.NormalizeAmbiguousTime(llmTime, originalText);
        // 显式时段词原样返回（不归一化、不修正）
        Assert.Equal(llmTime, result);
    }

    /// <summary>
    /// 服务器 UTC 时区 bug 回归测试：
    /// 用户北京时间 20:28 输入"6点半喝了130奶"，LLM 被误导返回 06:30。
    /// 修复后后端传 ChinaTime.Now（CST 20:28）作基准，应修正为 18:30（最近的过去），
    /// 而不是用服务器本地时间 UTC 12:28 判定 18:30 是"未来"而保持 06:30。
    /// </summary>
    [Fact]
    public void NormalizeTimeFields_ServerUtcBug_CnNowBasePicksPm()
    {
        // LLM 返回 06:30（被 UTC prompt 误导）
        var items = new List<AiNoteParseItem> { new() { RecordType = RecordType.Feed, Time = "06:30" } };
        // 基准 = 北京时间 20:28（修复后 AiNoteService 传 ChinaTime.Now）
        var cnNow = new DateTime(2026, 8, 26, 20, 28, 0);
        AiNoteRuleParser.NormalizeTimeFields(items, "6点半喝了130奶", cnNow);
        Assert.Equal("2026-08-26 18:30", items[0].Time);
    }

    /// <summary>
    /// 服务器 UTC 时区 bug 回归测试（3点20 场景）：
    /// 用户北京时间 20:27 输入"3点20大便一次"，LLM 返回 03:20，
    /// 以 CST 20:27 为基准应修正为 15:20。
    /// </summary>
    [Fact]
    public void NormalizeTimeFields_ServerUtcBug_AmToPm()
    {
        var items = new List<AiNoteParseItem> { new() { RecordType = RecordType.Diaper, Time = "03:20" } };
        var cnNow = new DateTime(2026, 8, 26, 20, 27, 0);
        AiNoteRuleParser.NormalizeTimeFields(items, "3点20大便一次", cnNow);
        Assert.Equal("2026-08-26 15:20", items[0].Time);
    }

    /// <summary>
    /// 凌晨场景（此前"1点半"问题的方向相反验证）：
    /// 用户北京时间 05:00 输入"1点半喝了20ml"，LLM 返回 13:30，
    /// 以 CST 05:00 为基准：PM 13:30 未到、AM 01:30 已过去 → 选 01:30。
    /// </summary>
    [Fact]
    public void NormalizeTimeFields_EarlyMorningPmToAm()
    {
        var items = new List<AiNoteParseItem> { new() { RecordType = RecordType.Feed, Time = "13:30" } };
        var cnNow = new DateTime(2026, 8, 26, 5, 0, 0);
        AiNoteRuleParser.NormalizeTimeFields(items, "1点半喝了20ml", cnNow);
        Assert.Equal("2026-08-26 01:30", items[0].Time);
    }

    /// <summary>
    /// ChinaTime：北京时间应为 UTC+8（不依赖系统时区，服务器 UTC 环境下仍正确）
    /// </summary>
    [Fact]
    public void ChinaTime_IsUtcPlus8()
    {
        var utcNow = DateTime.UtcNow;
        var cn = ChinaTime.Now;
        var diff = cn - utcNow;
        // 时区偏移恰好 8 小时（允许跨越秒级边界的少量误差）
        Assert.InRange(diff.TotalHours, 7.99, 8.01);
    }

    /// <summary>
    /// NormalizeAmbiguousTime：用户显式说 13~23 点（24小时制）或 0 点时不触发修正
    /// </summary>
    [Theory]
    [InlineData("13:00", "13点吃奶")]   // 用户显式说 13 点（24小时制），不触发
    [InlineData("00:30", "0点半醒了")]   // 0 点无 AM/PM 歧义，不触发
    [InlineData("12:00", "12点吃奶")]   // 12 点无 AM/PM 歧义，不触发
    public void NormalizeAmbiguousTime_OutOfRange_NoChange(string llmTime, string originalText)
    {
        var result = AiNoteRuleParser.NormalizeAmbiguousTime(llmTime, originalText);
        // 24小时制或无歧义时间不修正，原样返回
        Assert.Equal(llmTime, result);
    }
}
