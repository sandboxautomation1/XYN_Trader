using System.Globalization;
using XYN_Trader.Models;

namespace XYN_Trader.Services;

/// <summary>
/// Evaluates XAUUSD scenarios against recent MT5 candles and daily FRED cross-market context.
/// Signals here are informational; this service never submits orders.
/// </summary>
public sealed class ScenarioAssessmentService(
    Mt5MarketDataProvider marketProvider,
    FredMarketDataProvider fredMarketDataProvider,
    IConfiguration configuration)
{
    private const int CandleCount = 300;
    private const int EmaShortPeriod = 20;
    private const int EmaLongPeriod = 50;
    private const int EmaTrendPeriod = 200;
    private const int IndicatorPeriod = 14;

    private static readonly ScenarioDefinition[] GeneralScenarios =
    [
        new("bull-trend-continuation", "Продължение на възходящ тренд"),
        new("bear-trend-continuation", "Продължение на низходящ тренд"),
        new("consolidation-breakout", "Пробив от консолидация"),
        new("false-breakout-range", "Фалшив пробив и връщане в диапазона"),
        new("overextended-trend", "Тренд, но прекомерно разтеглен"),
        new("rsi-macd-divergence", "Дивергенция между цена и RSI/MACD"),
        new("range-mean-reversion", "Връщане към средната стойност в диапазон"),
        new("dxy-yield-confirmed-breakout", "Пробив с потвърждение от DXY и доходността"),
        new("news-spike-stabilization", "Новина, spike и стабилизиране")
    ];

    private static readonly ScenarioDefinition[] ShortTermScenarios =
    [
        new("m5-upside-retest", "Пробив нагоре и повторен тест — 5 минути"),
        new("m5-downside-retest", "Пробив надолу и повторен тест — 5 минути"),
        new("m5-false-breakout", "Фалшив пробив — 5 минути")
    ];

    private static readonly ScenarioDefinition[] AdditionalScenarios =
    [
        new("liquidity-sweep-reversal", "Ликвидностен sweep и обръщане"),
        new("double-bottom-top-reversal", "Обръщане при двойно дъно или двоен връх"),
        new("impulse-breakout-shallow-pullback", "Импулсен пробив и плитко запълване"),
        new("timeframe-conflict-resolution", "Конфликт между времеви рамки"),
        new("higher-timeframe-zone-rejection", "Отхвърляне от дневна или седмична зона"),
        new("post-trend-consolidation", "Следтрендова консолидация преди ново движение")
    ];

    private static readonly IReadOnlyDictionary<string, ScenarioGuidance> GuidanceById =
        new Dictionary<string, ScenarioGuidance>(StringComparer.Ordinal)
        {
            ["bull-trend-continuation"] = new(
                "След корекция към EMA 20/50 и потвърждение е възможно възходящият тренд да продължи към следваща съпротива.",
                "Изчакай ретест на EMA 20/50 и бичо затваряне над локалния връх. Ако структурата се наруши надолу, setup-ът отпада.",
                "При BUY планирай вход след ретеста, стоп под swing дъното и цел към следващата съпротива или около 2R; не преследвай вече отминала цена."),
            ["bear-trend-continuation"] = new(
                "След корекция към EMA 20/50 и потвърждение е възможно низходящият тренд да продължи към следваща подкрепа.",
                "Изчакай ретест на EMA 20/50 и мечо затваряне под локалното дъно. Ако цената се задържи над структурата, setup-ът отпада.",
                "При SELL планирай вход след ретеста, стоп над swing върха и цел към следващата подкрепа или около 2R; не преследвай вече отминала цена."),
            ["consolidation-breakout"] = new(
                "При потвърден пробив цената може да продължи в посоката на излизане от диапазона.",
                "Не реагирай на единичен фитил. Изчакай затваряне извън диапазона, повишена активност и задържан повторен тест.",
                "Следвай само потвърдената посока; постави стоп от другата страна на диапазона и провери дали следващата зона оставя достатъчно място за целта."),
            ["false-breakout-range"] = new(
                "Неуспешният пробив може да върне цената към средата, а понякога и към противоположната граница на диапазона.",
                "Изчакай затваряне обратно в диапазона, отхвърляне на границата и пробив на вътрешната структура.",
                "Търгувай само потвърденото движение обратно към диапазона; стопът остава отвъд sweep екстремума, а първата цел е средата му."),
            ["overextended-trend"] = new(
                "Прекомерното разтягане подсказва забавяне или корекция; само структурно потвърждение допуска възможен обрат.",
                "За отворена позиция прецени намаляване на риска или стоп по структура. Не отваряй контратренд позиция само заради RSI.",
                "При потвърден обратен сигнал използвай по-малък риск, стоп отвъд swing екстремума и близка реалистична цел; без обратен пробив остани извън нов вход."),
            ["rsi-macd-divergence"] = new(
                "Отслабващият импулс може да доведе до корекция или обръщане след пробив на локалната структура.",
                "Третирай дивергенцията като предупреждение. Изчакай затваряне отвъд обратната структура и по възможност ретест.",
                "При потвърждение използвай сигнала в посоката на структурния обрат; стопът е отвъд последния swing, а първата цел е EMA 50 или близка зона."),
            ["range-mean-reversion"] = new(
                "При запазен диапазон реакцията от граница може да върне цената към средата му.",
                "Изчакай докосване на граница и потвърдена свещ обратно в диапазона. Пропусни setup-а, ако ADX и пробивът показват нов тренд.",
                "При BUY от долната граница или SELL от горната планирай първа цел към средата на диапазона и стоп извън границата."),
            ["dxy-yield-confirmed-breakout"] = new(
                "Пробивът на златото може да продължи, когато DXY и US10Y не му противоречат.",
                "Изисквай потвърждение от самото XAUUSD и съгласие и на двата външни филтъра; DXY сам по себе си не е вход.",
                "Вземай посоката само от потвърдения пробив на XAUUSD, а DXY/US10Y използвай за контекст. При липса на съгласие не отваряй сделка."),
            ["news-spike-stabilization"] = new(
                "След първоначалния новинарски spike може да се оформи второ, по-стабилно движение след нов диапазон.",
                "Изчакай спад на волатилността, оформяне на диапазон и затваряне плюс ретест. Избягвай вход при разширен спред.",
                "След стабилизация използвай по-малък размер, стоп според новата структура и цел към следващата зона; не търгувай първоначалния spike."),
            ["m5-upside-retest"] = new(
                "Задържаната съпротива може да стане подкрепа и да позволи продължение нагоре.",
                "Изчакай повторен тест, бичо отхвърляне и потвърждаващо затваряне; пропусни, ако цената затвори обратно под нивото.",
                "При BUY планирай вход след потвърждението на по-ниската рамка, стоп под локалното дъно и цел към следващата съпротива."),
            ["m5-downside-retest"] = new(
                "Задържаната подкрепа може да стане съпротива и да позволи продължение надолу.",
                "Изчакай повторен тест, мечо отхвърляне и потвърждаващо затваряне; пропусни, ако цената затвори обратно над нивото.",
                "При SELL планирай вход след потвърждението на по-ниската рамка, стоп над локалния връх и цел към следващата подкрепа."),
            ["m5-false-breakout"] = new(
                "Фалшивият пробив може да върне цената към средата на близкия диапазон.",
                "Изчакай затваряне обратно в диапазона, неуспешно продължение и пробив на малката структура в обратната посока.",
                "След потвърждение планирай обратния сигнал със стоп отвъд фалшивия екстремум и първа цел към средата на диапазона."),
            ["liquidity-sweep-reversal"] = new(
                "След sweep и бързо връщане цената може да се отдалечи от събрана ликвидност към вътрешността на диапазона.",
                "Изчакай обратен структурен пробив на по-ниската рамка след sweep-а; ако цената отново се задържи извън екстремума, setup-ът се отменя.",
                "При SELL след sweep на връх или BUY след sweep на дъно планирай стоп отвъд екстремума и първа цел към средата на диапазона."),
            ["double-bottom-top-reversal"] = new(
                "Пробивът на neckline след двоен тест може да започне обръщане към следващата зона или измерената цел на модела.",
                "Изчакай затваряне отвъд neckline и потвърждение на по-ниската рамка; не приемай само фитил за пробив.",
                "При BUY от двойно дъно или SELL от двоен връх постави стоп зад втория тест и провери свободното място до следващата зона."),
            ["impulse-breakout-shallow-pullback"] = new(
                "Силният пробив с плитък ретест може да продължи в посоката на импулса.",
                "Изчакай ретест приблизително 25–55%, задържане извън стария диапазон и потвърждаваща свещ; пропусни при широк спред или близка зона.",
                "Влез само в посоката на потвърдения импулс; стопът е зад зоната на запълване, а целта — следваща свободна зона при приемлив риск/печалба."),
            ["timeframe-conflict-resolution"] = new(
                "След корекция на по-ниската рамка е възможно възстановяване на тренда от по-високата рамка.",
                "Не обръщай позиция заради краткосрочен шум. Изчакай по-ниската рамка отново да се подреди с основната и да пробие структурата около важна зона.",
                "След подреждане търгувай само посоката на основната рамка; ако близка зона не оставя пространство за приблизително 2R, пропусни входа."),
            ["higher-timeframe-zone-rejection"] = new(
                "Потвърденото отхвърляне от D1 или петсесийна зона може да насочи цената към следваща подкрепа или съпротива.",
                "Изчакай структурна промяна на по-ниската рамка след реакцията; единичен фитил без потвърждение не е достатъчен.",
                "При BUY/SELL по посоката на отхвърлянето постави стоп отвъд зоната и пропусни сделката, ако следващият swing е прекалено близо."),
            ["post-trend-consolidation"] = new(
                "След компресия в силен тренд пробивът и задържането могат да възобновят предходното движение.",
                "Изчакай свит диапазон с намаляващи ATR/активност, пробив с по-висок обем и успешен ретест в посоката на тренда.",
                "След потвърждение следвай предходния тренд; стопът е отвъд консолидацията, а целта е следващата зона при достатъчно пространство.")
        };

    public async Task<ScenarioAssessmentReport> AssessAsync(
        CancellationToken cancellationToken = default,
        string? selectedGeneralTimeframe = null)
    {
        var symbol = GetSetting("Scenarios:Symbol", configuration["MT5Bridge:Symbol"] ?? "XAUUSD");
        var generalTimeframe = NormalizeTimeframe(
            selectedGeneralTimeframe,
            NormalizeTimeframe(configuration["Scenarios:GeneralTimeframe"], "H1"));
        var shortTimeframe = string.IsNullOrWhiteSpace(selectedGeneralTimeframe)
            ? NormalizeTimeframe(configuration["Scenarios:ShortTermTimeframe"], "M5")
            : LowerConfirmationTimeframe(generalTimeframe);
        var generalTask = marketProvider.GetSignalSnapshotAsync(symbol, generalTimeframe, CandleCount, cancellationToken);
        var shortTask = marketProvider.GetSignalSnapshotAsync(symbol, shortTimeframe, CandleCount, cancellationToken);
        var dailyTask = marketProvider.GetSignalSnapshotAsync(symbol, "D1", CandleCount, cancellationToken);
        var crossMarketTask = fredMarketDataProvider.GetCrossMarketContextAsync(cancellationToken);
        await Task.WhenAll(generalTask, shortTask, dailyTask, crossMarketTask);

        var generalResult = await generalTask;
        var shortResult = await shortTask;
        var dailyResult = await dailyTask;
        var crossMarketContext = await crossMarketTask;

        var general = TryCreateContext(generalResult, generalTimeframe, out var generalMessage);
        var shortTerm = TryCreateContext(shortResult, shortTimeframe, out var shortMessage);
        var daily = TryCreateContext(dailyResult, "D1", out var dailyMessage);
        var dxy = crossMarketContext.DollarIndex;
        var dxyMessage = crossMarketContext.DollarIndexUnavailableReason ?? string.Empty;
        var treasuryYield = crossMarketContext.TreasuryYield;
        var yieldMessage = crossMarketContext.TreasuryYieldUnavailableReason ?? string.Empty;

        var assessments = new List<ScenarioAssessmentResult>(12);
        if (general is null)
        {
            assessments.AddRange(GeneralScenarios.Select(definition => NoData(definition, generalTimeframe, generalMessage)));
        }
        else
        {
            assessments.Add(EvaluateTrendContinuation(GeneralScenarios[0], general, bullish: true));
            assessments.Add(EvaluateTrendContinuation(GeneralScenarios[1], general, bullish: false));
            assessments.Add(EvaluateConsolidationBreakout(GeneralScenarios[2], general));
            assessments.Add(EvaluateFalseBreakout(GeneralScenarios[3], general, generalTimeframe));
            assessments.Add(EvaluateOverextendedTrend(GeneralScenarios[4], general));
            assessments.Add(EvaluateDivergence(GeneralScenarios[5], general));
            assessments.Add(EvaluateMeanReversion(GeneralScenarios[6], general));
            assessments.Add(EvaluateCrossMarketBreakout(
                GeneralScenarios[7], general, dxy, dxyMessage, treasuryYield, yieldMessage));
            assessments.Add(EvaluateSpikeStabilization(GeneralScenarios[8], general));
        }

        if (shortTerm is null)
        {
            assessments.AddRange(ShortTermScenarios.Select(definition => NoData(definition, shortTimeframe, shortMessage)));
        }
        else
        {
            assessments.Add(EvaluateShortTermRetest(ShortTermScenarios[0], shortTerm, bullish: true));
            assessments.Add(EvaluateShortTermRetest(ShortTermScenarios[1], shortTerm, bullish: false));
            assessments.Add(EvaluateFalseBreakout(ShortTermScenarios[2], shortTerm, shortTimeframe));
        }

        assessments.Add(EvaluateLiquiditySweep(
            AdditionalScenarios[0], general, shortTerm, generalTimeframe, shortTimeframe, generalMessage, shortMessage));
        assessments.Add(EvaluateDoublePivotReversal(
            AdditionalScenarios[1], general, shortTerm, generalTimeframe, shortTimeframe, generalMessage, shortMessage));
        assessments.Add(EvaluateImpulseBreakoutPullback(
            AdditionalScenarios[2], general, generalTimeframe, generalMessage));
        assessments.Add(EvaluateTimeframeConflict(
            AdditionalScenarios[3], general, shortTerm, generalTimeframe, shortTimeframe, generalMessage, shortMessage));
        assessments.Add(EvaluateHigherTimeframeZoneRejection(
            AdditionalScenarios[4], general, daily, shortTerm, generalTimeframe, shortTimeframe,
            generalMessage, dailyMessage, shortMessage));
        assessments.Add(EvaluatePostTrendConsolidation(
            AdditionalScenarios[5], general, generalTimeframe, generalMessage));

        return new ScenarioAssessmentReport(DateTimeOffset.UtcNow, symbol, assessments)
        {
            CrossMarketContext = crossMarketContext
        };
    }

    private static ScenarioAssessmentResult EvaluateTrendContinuation(
        ScenarioDefinition definition,
        MarketContext context,
        bool bullish)
    {
        var direction = bullish ? "BUY" : "SELL";
        var trendAligned = bullish
            ? context.Price > context.Latest(context.Ema200) &&
              context.Latest(context.Ema20) > context.Latest(context.Ema50) &&
              context.Slope(context.Ema20, 5) > 0 && context.Slope(context.Ema50, 5) > 0 &&
              context.Latest(context.Adx) >= 20 && context.Latest(context.Rsi) > 50
            : context.Price < context.Latest(context.Ema200) &&
              context.Latest(context.Ema20) < context.Latest(context.Ema50) &&
              context.Slope(context.Ema20, 5) < 0 && context.Slope(context.Ema50, 5) < 0 &&
              context.Latest(context.Adx) >= 20 && context.Latest(context.Rsi) < 50;

        if (!trendAligned)
            return Pending(definition, context, "Изчаква условията", "WAIT",
                $"Не са потвърдени EMA 200/20/50, наклонът, ADX ≥ 20 и RSI {(bullish ? "> 50" : "< 50")} за възходящо/низходящо продължение.");

        if (!HasPullbackToEma(context, 8))
            return Pending(definition, context, "Изчаква връщане", "WAIT",
                "Трендовите филтри са изпълнени; цената още не е тествала EMA 20/50 в последните 8 затворени свещи.");

        var confirmed = bullish ? HasBullishStructureBreak(context, 3) : HasBearishStructureBreak(context, 3);
        return confirmed
            ? Confirmed(definition, context, direction,
                $"Трендът, връщането към EMA 20/50 и затварянето над/под локалната структура са потвърдени на {context.Timeframe}.")
            : Pending(definition, context, "Изчаква потвърждение", "WAIT",
                "Има връщане към EMA 20/50, но няма затваряне отвъд краткосрочната структура.");
    }

    private static ScenarioAssessmentResult EvaluateConsolidationBreakout(
        ScenarioDefinition definition,
        MarketContext context)
    {
        var range = context.RangeBeforeLast(20);
        var atr = context.Latest(context.Atr);
        var atrRatio = context.AtrRatio(20);
        var compressed = range.Width <= atr * 6 &&
            context.Latest(context.Adx) < 25 &&
            (double.IsFinite(atrRatio) ? atrRatio <= 1.05 : false) &&
            Math.Abs(context.Slope(context.Ema20, 5)) <= atr * 0.6;

        if (!compressed)
            return Pending(definition, context, "Изчаква консолидация", "WAIT",
                "MT5 не показва едновременно тесен диапазон, почти хоризонтална EMA 20, ADX под 25 и свиващ се ATR.");

        if (TryFindBreakoutRetest(context, 20, 8, 1.2, out var direction, out var reason))
            return Confirmed(definition, context, direction, reason);

        return Pending(definition, context, "Изчаква пробив и ретест", "WAIT",
            "Има свита консолидация; липсва затваряне извън диапазона с повишена tick активност и последващ успешен ретест.");
    }

    private static ScenarioAssessmentResult EvaluateFalseBreakout(
        ScenarioDefinition definition,
        MarketContext context,
        string timeframe)
    {
        var bars = context.Bars;
        var firstCandidate = Math.Max(25, bars.Length - 8);
        var foundSetup = false;

        for (var index = firstCandidate; index < bars.Length - 1; index++)
        {
            var reference = context.RangeBefore(index, 20);
            var candle = bars[index];
            var body = Math.Max(Math.Abs((double)(candle.Close - candle.Open)), context.Latest(context.Atr) * 0.05);
            var upperWick = (double)(candle.High - Math.Max(candle.Open, candle.Close));
            var lowerWick = (double)(Math.Min(candle.Open, candle.Close) - candle.Low);
            var falseUp = (double)candle.High > reference.High && (double)candle.Close < reference.High && upperWick >= body;
            var falseDown = (double)candle.Low < reference.Low && (double)candle.Close > reference.Low && lowerWick >= body;
            if (!falseUp && !falseDown)
                continue;

            foundSetup = true;
            var hasStructureBreak = falseUp
                ? HasBearishStructureBreak(context, 3, fromIndex: index + 1)
                : HasBullishStructureBreak(context, 3, fromIndex: index + 1);
            var hasMomentumWeakness = falseUp
                ? context.MacdDeclining(index)
                : context.MacdRising(index);
            if (hasStructureBreak && hasMomentumWeakness)
            {
                var signal = falseUp ? "SELL" : "BUY";
                return Confirmed(definition, context, signal,
                    $"Фалшивият пробив е върнат в диапазона; има отхвърляне, отслабващ MACD и обратен структурен пробив на {timeframe}.");
            }
        }

        return foundSetup
            ? Pending(definition, context, "Изчаква структурно потвърждение", "WAIT",
                "Цената се е върнала в диапазона след фитил извън границата; чака се отслабване на импулса и пробив на вътрешната структура.")
            : Pending(definition, context, "Изчаква фалшив пробив", "WAIT",
                "В последните затворени свещи няма фитил отвъд 20-свещния диапазон със затваряне обратно вътре.");
    }

    private static ScenarioAssessmentResult EvaluateOverextendedTrend(
        ScenarioDefinition definition,
        MarketContext context)
    {
        var atr = context.Latest(context.Atr);
        var distance = context.Price - context.Latest(context.Ema20);
        var extendedUp = distance > atr * 1.5 && context.Latest(context.Rsi) > 70;
        var extendedDown = distance < -atr * 1.5 && context.Latest(context.Rsi) < 30;
        var volatilityExpanded = context.AtrRatio(20) >= 1.2;
        var weakening = context.MacdContracting();

        if ((extendedUp || extendedDown) && volatilityExpanded && weakening)
        {
            var reversal = extendedUp && (double)context.Bars[^1].Close < context.Latest(context.Ema20) &&
                           HasBearishStructureBreak(context, 3)
                ? "SELL"
                : extendedDown && (double)context.Bars[^1].Close > context.Latest(context.Ema20) &&
                  HasBullishStructureBreak(context, 3)
                    ? "BUY"
                    : "WAIT";
            var reason = $"Цената е над 1.5 ATR от EMA 20, RSI е в крайна зона, ATR е повишен и MACD отслабва.{(reversal == "WAIT" ? " Не е потвърден обратен структурен пробив." : " Има затваряне през EMA 20 и обратен структурен пробив.")}";
            return reversal == "WAIT"
                ? Pending(definition, context, "Разтеглен тренд — повишен риск", reversal, reason)
                : Confirmed(definition, context, reversal, reason);
        }

        return Pending(definition, context, "Изчаква прекомерно разтягане", "WAIT",
            "Не са изпълнени заедно отклонение над 1.5 ATR от EMA 20, RSI над 70/под 30, повишен ATR и отслабване на MACD.");
    }

    private static ScenarioAssessmentResult EvaluateDivergence(
        ScenarioDefinition definition,
        MarketContext context)
    {
        var swingHighs = FindPivots(context.Bars, high: true, lookback: 60);
        var swingLows = FindPivots(context.Bars, high: false, lookback: 60);
        var bearish = HasBearishDivergence(context, swingHighs);
        var bullish = HasBullishDivergence(context, swingLows);

        if (bearish && HasBearishStructureBreak(context, 3))
            return Confirmed(definition, context, "SELL",
                "Цената е направила по-висок връх, RSI и MACD са отслабнали, а последната затворена свещ е пробила локалната подкрепа.");
        if (bullish && HasBullishStructureBreak(context, 3))
            return Confirmed(definition, context, "BUY",
                "Цената е направила по-ниско дъно, RSI и MACD са се повишили, а последната затворена свещ е пробила локалната съпротива.");
        if (bearish || bullish)
            return Pending(definition, context, "Изчаква структурно потвърждение", "WAIT",
                $"Открита е {(bearish ? "меча" : "бича")} дивергенция; последната затворена свещ още не е пробила обратната локална структура.");

        return Pending(definition, context, "Изчаква дивергенция", "WAIT",
            "Сред последните локални върхове/дъна няма едновременно несъответствие в цената, RSI и MACD.");
    }

    private static ScenarioAssessmentResult EvaluateMeanReversion(
        ScenarioDefinition definition,
        MarketContext context)
    {
        var range = context.RangeBeforeLast(40);
        var atr = context.Latest(context.Atr);
        var rangeMode = context.Latest(context.Adx) < 20 &&
            Math.Abs(context.Latest(context.Ema20) - context.Latest(context.Ema50)) <= atr * 0.5 &&
            range.Width <= atr * 10 && context.Latest(context.Rsi) is >= 30 and <= 70;
        if (!rangeMode)
            return Pending(definition, context, "Изчаква диапазон", "WAIT",
                "Не са налице едновременно ADX под 20, близки EMA 20/50, RSI между 30–70 и ясно ограничен диапазон.");

        var last = context.Bars[^1];
        var tolerance = atr * 0.5;
        if ((double)last.Low <= range.Low + tolerance && (double)last.Close > range.Low && last.Close > last.Open)
            return Confirmed(definition, context, "BUY",
                "Цената е реагирала бичо от долната граница на диапазона; начална цел е средата на диапазона.");
        if ((double)last.High >= range.High - tolerance && (double)last.Close < range.High && last.Close < last.Open)
            return Confirmed(definition, context, "SELL",
                "Цената е реагирала мечо от горната граница на диапазона; начална цел е средата на диапазона.");

        return Pending(definition, context, "Изчаква реакция от граница", "WAIT",
            "Диапазонният режим е налице, но последната затворена свещ не показва потвърдена реакция от горната или долната му граница.");
    }

    private static ScenarioAssessmentResult EvaluateCrossMarketBreakout(
        ScenarioDefinition definition,
        MarketContext gold,
        CrossMarketTrendReading? dxy,
        string dxyMessage,
        CrossMarketTrendReading? yield,
        string yieldMessage)
    {
        if (dxy is null || yield is null)
            return Pending(definition, gold, "Няма FRED данни за USD/US10Y", "WAIT",
                $"Този сценарий използва XAUUSD от MT5 и дневни USD/US10Y серии от FRED. USD: {dxyMessage} US10Y: {yieldMessage}");

        var range = gold.RangeBeforeLast(20);
        var last = gold.Bars[^1];
        var bullish = (double)last.Close > range.High &&
            dxy.Price < (decimal)dxy.Ema20 && dxy.Ema20 <= dxy.Ema50 &&
            yield.Price < (decimal)yield.Ema20 && yield.Ema20 <= yield.Ema50;
        var bearish = (double)last.Close < range.Low &&
            dxy.Price > (decimal)dxy.Ema20 && dxy.Ema20 >= dxy.Ema50 &&
            yield.Price > (decimal)yield.Ema20 && yield.Ema20 >= yield.Ema50;
        var dollarLabel = dxy.SeriesId == FredMarketDataProvider.DollarIndexDefaultSeriesId
            ? $"USD broad index (proxy за ICE DXY, {dxy.Source} {dxy.SeriesId})"
            : $"USD индекс ({dxy.Source} {dxy.SeriesId})";
        var yieldLabel = $"US10Y ({yield.Source} {yield.SeriesId})";

        if (bullish)
            return Confirmed(definition, gold, "BUY",
                $"XAUUSD затваря над 20-свещната съпротива; {dollarLabel} и {yieldLabel} са под EMA 20, а EMA 20 е под EMA 50.");
        if (bearish)
            return Confirmed(definition, gold, "SELL",
                $"XAUUSD затваря под 20-свещната подкрепа; {dollarLabel} и {yieldLabel} са над EMA 20, а EMA 20 е над EMA 50.");

        return Pending(definition, gold, "Изчаква външно потвърждение", "WAIT",
            "XAUUSD няма пробив, подкрепен едновременно от обратната посока на USD broad index и US10Y според дневните данни от FRED.");
    }

    private static ScenarioAssessmentResult EvaluateSpikeStabilization(
        ScenarioDefinition definition,
        MarketContext context)
    {
        var atrRatio = context.AtrRatio(20);
        var lastRange = (double)(context.Bars[^1].High - context.Bars[^1].Low);
        var spikeNow = atrRatio >= 1.6 || lastRange >= context.Latest(context.Atr) * 2.2;
        if (spikeNow)
            return Pending(definition, context, "Няма позиция около spike", "WAIT",
                "MT5 показва рязко увеличение на ATR/диапазона. Изчаква се първоначалният импулс да приключи и да се оформи нов диапазон.");

        var recentSpike = context.Atr.Skip(Math.Max(0, context.Atr.Length - 9)).Any(value =>
            double.IsFinite(value) && value >= context.AverageRecentAtr(20) * 1.6);
        if (recentSpike && atrRatio <= 1.4 && TryFindBreakoutRetest(context, 12, 7, 1.0, out var direction, out var reason))
            return Confirmed(definition, context, direction,
                $"След скорошна волатилност има по-стабилен ATR и потвърден пробив/ретест. {reason}");

        return Pending(definition, context, "Изчаква стабилизация", "WAIT",
            "Няма скорошен spike със стабилизиран ATR и потвърдено задържане/повторен тест на новото ниво.");
    }

    private static ScenarioAssessmentResult EvaluateShortTermRetest(
        ScenarioDefinition definition,
        MarketContext context,
        bool bullish)
    {
        var trend = bullish
            ? context.Latest(context.Ema20) > context.Latest(context.Ema50) && context.Latest(context.Rsi) > 50
            : context.Latest(context.Ema20) < context.Latest(context.Ema50) && context.Latest(context.Rsi) < 50;
        if (!trend)
            return Pending(definition, context, $"Изчаква {context.Timeframe} посока", "WAIT",
                $"На {context.Timeframe} EMA 20/50 и RSI не потвърждават {(bullish ? "възход" : "спад")}.");

        if (TryFindBreakoutRetest(context, 20, 8, 1.0, out var direction, out var reason) &&
            direction == (bullish ? "BUY" : "SELL"))
            return Confirmed(definition, context, direction,
                $"{context.Timeframe} пробивът, повторният тест и затварянето в посоката са потвърдени. {reason}");

        return Pending(definition, context, $"Изчаква пробив и {context.Timeframe} ретест", "WAIT",
            "Няма последователност от затваряне отвъд нивото, успешен повторен тест и последващо потвърждаващо затваряне.");
    }

    private static ScenarioAssessmentResult EvaluateLiquiditySweep(
        ScenarioDefinition definition,
        MarketContext? context,
        MarketContext? lowerTimeframe,
        string timeframe,
        string lowerTimeframeName,
        string contextMessage,
        string lowerTimeframeMessage)
    {
        if (context is null || lowerTimeframe is null)
            return NoData(definition, $"{timeframe} / {lowerTimeframeName}",
                $"Ликвидностният sweep изисква данни от двете рамки. {timeframe}: {contextMessage} {lowerTimeframeName}: {lowerTimeframeMessage}");

        if (!TryFindLiquiditySweep(context, out var bullish, out var sweepIndex))
            return Pending(definition, context, "Изчаква ликвидностен sweep", "WAIT",
                "Няма скорошен пробив на видим swing връх/дъно с връщане и отслабващ импулс.");

        var sweep = context.Bars[sweepIndex];
        var reversal = bullish ? "BUY" : "SELL";
        var sweepCloseUtc = sweep.TimeUtc + Duration(timeframe);
        if (HasStructureBreakSince(lowerTimeframe, bullish, sweepCloseUtc, 3))
            return Confirmed(definition, lowerTimeframe, reversal,
                $"Има sweep на {(bullish ? "предишно дъно" : "предишен връх")} на {timeframe}, връщане обратно и потвърден обратен структурен пробив на {lowerTimeframeName}.");

        return Pending(definition, lowerTimeframe, "Изчаква обратна структура", "WAIT",
            $"Sweep-ът е върнат обратно в диапазона, но {lowerTimeframeName} още не е пробил малката структура в посока {reversal}.");
    }

    private static ScenarioAssessmentResult EvaluateDoublePivotReversal(
        ScenarioDefinition definition,
        MarketContext? context,
        MarketContext? lowerTimeframe,
        string timeframe,
        string lowerTimeframeName,
        string contextMessage,
        string lowerTimeframeMessage)
    {
        if (context is null || lowerTimeframe is null)
            return NoData(definition, $"{timeframe} / {lowerTimeframeName}",
                $"Моделът изисква данни от двете рамки. {timeframe}: {contextMessage} {lowerTimeframeName}: {lowerTimeframeMessage}");

        var hasBottom = TryFindDoublePivot(context, high: false, out var bottomSecond, out var bottomNeckline, out var bottomExtreme);
        var hasTop = TryFindDoublePivot(context, high: true, out var topSecond, out var topNeckline, out var topExtreme);
        if (!hasBottom && !hasTop)
            return Pending(definition, context, "Изчаква двоен връх/дъно", "WAIT",
                "Не са открити два близки теста на зона с отслабващ импулс или осцилаторна дивергенция.");

        var bullish = hasBottom && (!hasTop || bottomSecond > topSecond);
        var neckline = bullish ? bottomNeckline : topNeckline;
        var secondPivot = bullish ? bottomSecond : topSecond;
        var secondExtreme = bullish ? bottomExtreme : topExtreme;
        var close = context.Bars[^1].Close;
        var breakout = bullish
            ? close > neckline + (decimal)(context.Latest(context.Atr) * 0.05)
            : close < neckline - (decimal)(context.Latest(context.Atr) * 0.05);
        if (!breakout)
            return Pending(definition, context, "Изчаква пробив на neckline", "WAIT",
                $"Има {(bullish ? "двойно дъно" : "двоен връх")} с отслабващ импулс; затваряне отвъд междинното ниво още липсва.");

        var direction = bullish ? "BUY" : "SELL";
        var breakoutCloseUtc = context.Bars[^1].TimeUtc + Duration(timeframe);
        if (HasStructureBreakSince(lowerTimeframe, bullish, breakoutCloseUtc, 3))
            return Confirmed(definition, lowerTimeframe, direction,
                $"Двата теста са в близка зона; цената затвори отвъд междинното ниво и {lowerTimeframeName} потвърди обратната структура. Стоп зоната е зад втория тест около {secondExtreme.ToString("0.#####", CultureInfo.InvariantCulture)}.");

        return Pending(definition, lowerTimeframe, "Изчаква потвърждение на ретеста", "WAIT",
            $"Затварянето отвъд neckline е налице, но {lowerTimeframeName} още не е потвърдил структурата след пробива.");
    }

    private static ScenarioAssessmentResult EvaluateImpulseBreakoutPullback(
        ScenarioDefinition definition,
        MarketContext? context,
        string timeframe,
        string contextMessage)
    {
        if (context is null)
            return NoData(definition, timeframe, contextMessage);

        var atr = context.Latest(context.Atr);
        if (atr <= 0 || !double.IsFinite(atr))
            return Pending(definition, context, "Няма валиден ATR", "WAIT", "MT5 не предоставя валиден ATR за импулсната оценка.");

        var spread = context.Market.Ask is > 0m && context.Market.Bid is > 0m
            ? context.Market.Ask.Value - context.Market.Bid.Value
            : 0m;
        if (spread > (decimal)atr * 0.15m)
            return Pending(definition, context, "Изчаква нормален спред", "WAIT",
                "Текущият MT5 спред е над 0.15 ATR; не се потвърждава вход при разширено изпълнение.");

        var bars = context.Bars;
        var sawImpulse = false;
        var sawPullback = false;
        var first = Math.Max(21, bars.Length - 12);
        for (var breakoutIndex = first; breakoutIndex < bars.Length - 2; breakoutIndex++)
        {
            var atrAtBreakout = context.Atr[breakoutIndex];
            if (!double.IsFinite(atrAtBreakout) || atrAtBreakout <= 0)
                continue;

            var prior = context.RangeBefore(breakoutIndex, 20);
            var impulse = bars[breakoutIndex];
            var body = Math.Abs((double)(impulse.Close - impulse.Open));
            var bullish = (double)impulse.Close > prior.High && impulse.Close > impulse.Open &&
                body >= atrAtBreakout * 0.8 &&
                context.Ema20[breakoutIndex] > context.Ema50[breakoutIndex] &&
                context.SlopeAt(context.Ema20, breakoutIndex, 4) > 0 &&
                context.Adx[breakoutIndex] >= 18 && context.Adx[breakoutIndex] > context.Adx[Math.Max(0, breakoutIndex - 3)] &&
                context.AtrRatioAt(breakoutIndex, 10) > 1.02;
            var bearish = (double)impulse.Close < prior.Low && impulse.Close < impulse.Open &&
                body >= atrAtBreakout * 0.8 &&
                context.Ema20[breakoutIndex] < context.Ema50[breakoutIndex] &&
                context.SlopeAt(context.Ema20, breakoutIndex, 4) < 0 &&
                context.Adx[breakoutIndex] >= 18 && context.Adx[breakoutIndex] > context.Adx[Math.Max(0, breakoutIndex - 3)] &&
                context.AtrRatioAt(breakoutIndex, 10) > 1.02;
            if (!bullish && !bearish)
                continue;

            sawImpulse = true;
            var volumeRatio = context.VolumeRatio(breakoutIndex, 20);
            if (volumeRatio is null || volumeRatio < 1.1)
                continue;

            var impulseRange = (double)(impulse.High - impulse.Low);
            if (impulseRange <= 0)
                continue;

            for (var retestIndex = breakoutIndex + 1; retestIndex < bars.Length - 1; retestIndex++)
            {
                var retest = bars[retestIndex];
                var retracement = bullish
                    ? ((double)impulse.High - (double)retest.Low) / impulseRange
                    : ((double)retest.High - (double)impulse.Low) / impulseRange;
                var shallow = retracement is >= 0.25 and <= 0.55;
                var heldBreakout = bullish
                    ? retest.Close >= (decimal)prior.High
                    : retest.Close <= (decimal)prior.Low;
                if (!shallow || !heldBreakout)
                    continue;

                sawPullback = true;
                var confirmation = bars[^1];
                var confirms = bullish
                    ? confirmation.Close > retest.High && confirmation.Close > (decimal)prior.High
                    : confirmation.Close < retest.Low && confirmation.Close < (decimal)prior.Low;
                if (!confirms || IsBlockedByNearbyPivot(context, bullish, confirmation.Close, atr))
                    continue;

                var direction = bullish ? "BUY" : "SELL";
                return Confirmed(definition, context, direction,
                    $"Импулсният пробив е последван от {retracement:P0} корекция, която задържа старото ниво; има потвърждаващо затваряне. Tick volume е {volumeRatio.Value.ToString("0.00", CultureInfo.InvariantCulture)}× спрямо средното.");
            }
        }

        return sawPullback
            ? Pending(definition, context, "Изчаква продължение без близка зона", "WAIT",
                "Плиткият ретест е задържал пробитото ниво, но липсва потвърждаващо затваряне или има близък исторически swing срещу движението.")
            : sawImpulse
                ? Pending(definition, context, "Изчаква плитък ретест", "WAIT",
                    "Импулсът и тенденцията са налице; цената още не е направила допустим 25–55% ретест без връщане в стария диапазон.")
                : Pending(definition, context, "Изчаква импулсен пробив", "WAIT",
                    "Няма скорошно затваряне извън 20-свещната структура с подредени EMA, нарастващи ADX/ATR и повишена активност.");
    }

    private static ScenarioAssessmentResult EvaluateTimeframeConflict(
        ScenarioDefinition definition,
        MarketContext? higher,
        MarketContext? lower,
        string higherName,
        string lowerName,
        string higherMessage,
        string lowerMessage)
    {
        if (higher is null || lower is null)
            return NoData(definition, $"{higherName} / {lowerName}",
                $"Нужни са едновременно по-висока и по-ниска рамка. {higherName}: {higherMessage} {lowerName}: {lowerMessage}");

        var direction = GetTrendDirection(higher, minimumAdx: 20);
        if (direction is null)
            return Pending(definition, higher, $"Изчаква ясен {higherName} тренд", "WAIT",
                "По-високата рамка няма еднозначно подреждане на EMA 20/50, RSI и ADX.");

        if (!IsNearHigherTimeframePivot(higher, lower.Price, 1.25))
            return Pending(definition, higher, "Изчаква важна зона", "WAIT",
                "Трендът на по-високата рамка е ясен, но цената не е близо до скорошна swing зона за контролирано приключване на корекцията.");

        var bullish = direction == "BUY";
        var recentConflict = HasRecentCounterTrend(lower, bullish, 12);
        var lowerTrendAligned = GetTrendDirection(lower, minimumAdx: 12) == direction;
        if (recentConflict && lowerTrendAligned && HasDirectionalStructureBreak(lower, bullish, 3))
        {
            var levels = CalculateTradeLevels(lower, direction);
            if (!HasRoomToNextPivot(higher, bullish, lower.Market.Price, levels?.StopLoss))
                return Pending(definition, lower, "Недостатъчно място до следваща зона", "WAIT",
                    $"Посоката на {higherName} и структурата на {lowerName} са подредени, но следващата историческа зона не оставя пространство за план с цел около 2R.");

            return Confirmed(definition, lower, direction,
                $"{higherName} трендът остава {direction}; след скорошен обратен импулс на {lowerName}, рамката отново е подредена и е пробила структурата в основната посока.");
        }

        return Pending(definition, lower, recentConflict
                ? "Изчаква край на корекцията"
                : "Изчаква конфликт около зона",
            "WAIT",
            recentConflict
                ? $"Има противоположен импулс на {lowerName}, но той още не е завършил с повторно подреждане и пробив в посоката {direction} на {higherName}."
                : $"Изчаква се обратен импулс на {lowerName} около важна зона, последван от подреждане и пробив в посоката {direction} на {higherName}.");
    }

    private static ScenarioAssessmentResult EvaluateHigherTimeframeZoneRejection(
        ScenarioDefinition definition,
        MarketContext? hourly,
        MarketContext? daily,
        MarketContext? lower,
        string hourlyName,
        string lowerName,
        string hourlyMessage,
        string dailyMessage,
        string lowerMessage)
    {
        if (hourly is null || daily is null || lower is null)
            return NoData(definition, $"D1 / {hourlyName} / {lowerName}",
                $"Нужни са дневни зони и потвърждение на по-ниска рамка. D1: {dailyMessage} {hourlyName}: {hourlyMessage} {lowerName}: {lowerMessage}");

        var dailyHighs = FindPivots(daily.Bars, high: true, lookback: 100)
            .Select(index => (double)daily.Bars[index].High).ToList();
        var dailyLows = FindPivots(daily.Bars, high: false, lookback: 100)
            .Select(index => (double)daily.Bars[index].Low).ToList();
        var closedDays = daily.Bars.TakeLast(5).ToArray();
        if (closedDays.Length >= 5)
        {
            dailyHighs.Add(closedDays.Max(candle => (double)candle.High));
            dailyLows.Add(closedDays.Min(candle => (double)candle.Low));
        }

        var hourlyAtr = hourly.Latest(hourly.Atr);
        var dailyAtr = daily.Latest(daily.Atr);
        var tolerance = Math.Max(hourlyAtr * 0.45, dailyAtr * 0.12);
        var first = Math.Max(0, hourly.Bars.Length - 8);
        var sawRejection = false;
        for (var index = first; index < hourly.Bars.Length; index++)
        {
            var candle = hourly.Bars[index];
            var open = (double)candle.Open;
            var close = (double)candle.Close;
            var high = (double)candle.High;
            var low = (double)candle.Low;
            var body = Math.Max(Math.Abs(close - open), hourlyAtr * 0.05);
            var bullishZone = dailyLows.Any(level => low <= level + tolerance && close > level && close > open &&
                Math.Min(open, close) - low >= body * 0.7);
            var bearishZone = dailyHighs.Any(level => high >= level - tolerance && close < level && close < open &&
                high - Math.Max(open, close) >= body * 0.7);
            if (!bullishZone && !bearishZone)
                continue;

            sawRejection = true;
            var isBullish = bullishZone && (!bearishZone || close >= (double)candle.Open);
            var direction = isBullish ? "BUY" : "SELL";
            var reactionCloseUtc = candle.TimeUtc + Duration(hourlyName);
            if (HasStructureBreakSince(lower, isBullish, reactionCloseUtc, 3))
            {
                var levels = CalculateTradeLevels(lower, direction);
                if (!HasRoomToNextPivot(hourly, isBullish, lower.Market.Price, levels?.StopLoss))
                    return Pending(definition, lower, "Недостатъчно място до следваща зона", "WAIT",
                        $"Реакцията от дневната/седмичната зона и {lowerName} структурата са налице, но близък swing ограничава потенциалната цел под 2R.");

                return Confirmed(definition, lower, direction,
                    $"{hourlyName} е отхвърлил {(isBullish ? "дневна подкрепа" : "дневна съпротива")}; реакцията съвпада с дневен swing или rolling 5-сесиен екстремум и {lowerName} потвърди структурната промяна.");
            }
        }

        return Pending(definition, hourly,
            sawRejection ? "Изчаква потвърждение на реакцията" : "Изчаква дневна/седмична зона",
            "WAIT",
            sawRejection
                ? $"Има реакция от по-висока времева зона, но {lowerName} още не е затворил отвъд малката структура."
                : "Цената не е отхвърлила скорошен D1 swing или rolling 5-сесиен връх/дъно с потвърждаваща свещ.");
    }

    private static ScenarioAssessmentResult EvaluatePostTrendConsolidation(
        ScenarioDefinition definition,
        MarketContext? context,
        string timeframe,
        string contextMessage)
    {
        if (context is null)
            return NoData(definition, timeframe, contextMessage);

        var direction = GetTrendDirection(context, minimumAdx: 22);
        if (direction is null)
            return Pending(definition, context, "Изчаква предходен тренд", "WAIT",
                "Не се вижда достатъчно силен предходен тренд с EMA 20/50 и ADX над 22.");

        if (TryFindTrendConsolidationBreakout(context, direction, out var reason))
            return Confirmed(definition, context, direction, reason);

        var range = context.RangeBeforeLast(12);
        var atr = context.Latest(context.Atr);
        var compressed = range.Width <= atr * 5 && context.AtrRatio(10) <= 1.05;
        return Pending(definition, context,
            compressed ? "Изчаква пробив и задържане" : "Изчаква свиване след тренда",
            "WAIT",
            compressed
                ? $"След {direction} тренд има тесен диапазон, но няма затваряне с повишена активност, успешен ретест и продължение в същата посока."
                : "Липсва съвкупност от запазена swing структура, свиващи се ATR/обем и тесен диапазон преди новото движение.");
    }

    private static bool TryFindLiquiditySweep(MarketContext context, out bool bullish, out int sweepIndex)
    {
        bullish = false;
        sweepIndex = -1;
        var first = Math.Max(20, context.Bars.Length - 8);
        for (var index = context.Bars.Length - 1; index >= first; index--)
        {
            var candle = context.Bars[index];
            var range = context.RangeBefore(index, 20);
            var body = Math.Max(Math.Abs((double)(candle.Close - candle.Open)), context.Atr[index] * 0.05);
            var upperWick = (double)(candle.High - Math.Max(candle.Open, candle.Close));
            var lowerWick = (double)(Math.Min(candle.Open, candle.Close) - candle.Low);
            var sweptHigh = (double)candle.High > range.High && (double)candle.Close < range.High &&
                upperWick >= body * 0.7 && (context.MacdDeclining(index) || context.Rsi[index] < context.Rsi[index - 2]);
            var sweptLow = (double)candle.Low < range.Low && (double)candle.Close > range.Low &&
                lowerWick >= body * 0.7 && (context.MacdRising(index) || context.Rsi[index] > context.Rsi[index - 2]);
            if (!sweptHigh && !sweptLow)
                continue;

            bullish = sweptLow && (!sweptHigh || lowerWick >= upperWick);
            sweepIndex = index;
            return true;
        }
        return false;
    }

    private static bool TryFindDoublePivot(
        MarketContext context,
        bool high,
        out int secondPivot,
        out decimal neckline,
        out decimal secondExtreme)
    {
        secondPivot = -1;
        neckline = 0m;
        secondExtreme = 0m;
        var pivots = FindPivots(context.Bars, high, lookback: 100);
        if (pivots.Count < 2)
            return false;

        var tolerance = context.Latest(context.Atr) * 0.45;
        for (var newerPosition = pivots.Count - 1; newerPosition > 0; newerPosition--)
        {
            var newer = pivots[newerPosition];
            if (newer < context.Bars.Length - 45)
                break;
            for (var olderPosition = newerPosition - 1; olderPosition >= 0; olderPosition--)
            {
                var older = pivots[olderPosition];
                var gap = newer - older;
                if (gap < 4 || gap > 50)
                    continue;

                var newerValue = high ? (double)context.Bars[newer].High : (double)context.Bars[newer].Low;
                var olderValue = high ? (double)context.Bars[older].High : (double)context.Bars[older].Low;
                if (Math.Abs(newerValue - olderValue) > tolerance)
                    continue;

                var oscillatorDivergence = high
                    ? context.Rsi[newer] < context.Rsi[older] - 1.5 || context.MacdHistogram[newer] < context.MacdHistogram[older]
                    : context.Rsi[newer] > context.Rsi[older] + 1.5 || context.MacdHistogram[newer] > context.MacdHistogram[older];
                if (!oscillatorDivergence)
                    continue;

                var between = context.Bars.Skip(older + 1).Take(gap - 1).ToArray();
                if (between.Length == 0)
                    continue;

                secondPivot = newer;
                neckline = high
                    ? between.Min(candle => candle.Low)
                    : between.Max(candle => candle.High);
                secondExtreme = high ? context.Bars[newer].High : context.Bars[newer].Low;
                return true;
            }
        }
        return false;
    }

    private static string? GetTrendDirection(MarketContext context, double minimumAdx) =>
        GetTrendDirectionAt(context, context.Bars.Length - 1, minimumAdx);

    private static string? GetTrendDirectionAt(MarketContext context, int index, double minimumAdx)
    {
        if (index < 5 || index >= context.Bars.Length ||
            !double.IsFinite(context.Ema200[index]) || !double.IsFinite(context.Adx[index]) ||
            !double.IsFinite(context.Rsi[index]))
            return null;

        var close = (double)context.Bars[index].Close;
        var ema20 = context.Ema20[index];
        var ema50 = context.Ema50[index];
        if (close > context.Ema200[index] && ema20 > ema50 &&
            context.SlopeAt(context.Ema20, index, 5) > 0 && context.Adx[index] >= minimumAdx && context.Rsi[index] > 50)
            return "BUY";
        if (close < context.Ema200[index] && ema20 < ema50 &&
            context.SlopeAt(context.Ema20, index, 5) < 0 && context.Adx[index] >= minimumAdx && context.Rsi[index] < 50)
            return "SELL";
        return null;
    }

    private static bool IsNearHigherTimeframePivot(MarketContext context, double price, double atrTolerance)
    {
        var atr = context.Latest(context.Atr);
        if (!double.IsFinite(atr) || atr <= 0)
            return false;
        var levels = FindPivots(context.Bars, high: true, lookback: 80)
            .Select(index => (double)context.Bars[index].High)
            .Concat(FindPivots(context.Bars, high: false, lookback: 80)
                .Select(index => (double)context.Bars[index].Low));
        return levels.Any(level => Math.Abs(price - level) <= atr * atrTolerance);
    }

    private static bool HasRecentCounterTrend(MarketContext context, bool higherTimeframeBullish, int lookback)
    {
        var first = Math.Max(0, context.Bars.Length - lookback - 1);
        for (var index = first; index < context.Bars.Length - 1; index++)
        {
            var opposing = higherTimeframeBullish
                ? context.Ema20[index] < context.Ema50[index] && context.Rsi[index] < 50
                : context.Ema20[index] > context.Ema50[index] && context.Rsi[index] > 50;
            if (opposing)
                return true;
        }
        return false;
    }

    private static bool HasDirectionalStructureBreak(MarketContext context, bool bullish, int lookback) =>
        bullish ? HasBullishStructureBreak(context, lookback) : HasBearishStructureBreak(context, lookback);

    private static bool HasStructureBreakSince(
        MarketContext context,
        bool bullish,
        DateTimeOffset sinceUtc,
        int lookback)
    {
        var lastIndex = context.Bars.Length - 1;
        if (lastIndex < lookback || context.Bars[lastIndex].TimeUtc < sinceUtc)
            return false;

        var start = lastIndex - lookback;
        var prior = context.Bars.Skip(start).Take(lookback).ToArray();
        var last = context.Bars[lastIndex];
        return bullish
            ? last.Close > prior.Max(candle => candle.High) && last.Close > last.Open
            : last.Close < prior.Min(candle => candle.Low) && last.Close < last.Open;
    }

    private static bool IsBlockedByNearbyPivot(MarketContext context, bool bullish, decimal price, double atr)
    {
        var pivots = FindPivots(context.Bars, high: bullish, lookback: 100)
            .Select(index => bullish ? (double)context.Bars[index].High : (double)context.Bars[index].Low);
        return bullish
            ? pivots.Any(level => level > (double)price && level - (double)price < atr * 1.5)
            : pivots.Any(level => level < (double)price && (double)price - level < atr * 1.5);
    }

    private static bool HasRoomToNextPivot(
        MarketContext context,
        bool bullish,
        decimal entry,
        decimal? stopLoss)
    {
        if (stopLoss is null)
            return false;
        var risk = Math.Abs(entry - stopLoss.Value);
        if (risk <= 0m)
            return false;

        var pivots = FindPivots(context.Bars, high: bullish, lookback: 100)
            .Select(index => bullish ? context.Bars[index].High : context.Bars[index].Low)
            .Where(level => bullish ? level > entry : level < entry)
            .ToArray();
        if (pivots.Length == 0)
            return true;

        var nearestDistance = bullish
            ? pivots.Min(level => level - entry)
            : pivots.Min(level => entry - level);
        return nearestDistance >= risk * 2m;
    }

    private static bool TryFindTrendConsolidationBreakout(
        MarketContext context,
        string trendDirection,
        out string reason)
    {
        reason = string.Empty;
        var bullish = trendDirection == "BUY";
        var bars = context.Bars;
        var first = Math.Max(20, bars.Length - 12);
        for (var breakoutIndex = first; breakoutIndex < bars.Length - 2; breakoutIndex++)
        {
            if (GetTrendDirectionAt(context, breakoutIndex - 1, minimumAdx: 20) != trendDirection)
                continue;

            var atr = context.Atr[breakoutIndex];
            var range = context.RangeBefore(breakoutIndex, 12);
            if (!double.IsFinite(atr) || range.Width > atr * 5 ||
                context.AtrRatioAt(breakoutIndex, 8) > 1.05)
                continue;

            var consolidationVolume = context.AverageVolumeBefore(breakoutIndex, 5);
            var priorVolume = context.AverageVolumeBefore(breakoutIndex - 5, 15);
            if (consolidationVolume is null || priorVolume is null || consolidationVolume >= priorVolume * 0.9)
                continue;

            var breakout = bars[breakoutIndex];
            var volumeRatio = context.VolumeRatio(breakoutIndex, 20);
            var brokeOut = bullish
                ? (double)breakout.Close > range.High && volumeRatio >= 1.1
                : (double)breakout.Close < range.Low && volumeRatio >= 1.1;
            if (!brokeOut)
                continue;

            for (var retestIndex = breakoutIndex + 1; retestIndex < bars.Length - 1; retestIndex++)
            {
                var retest = bars[retestIndex];
                var tolerance = atr * 0.25;
                var held = bullish
                    ? (double)retest.Low <= range.High + tolerance && (double)retest.Close >= range.High
                    : (double)retest.High >= range.Low - tolerance && (double)retest.Close <= range.Low;
                if (!held)
                    continue;

                var confirmation = bars[^1];
                var confirmed = bullish
                    ? confirmation.Close > retest.High
                    : confirmation.Close < retest.Low;
                if (!confirmed)
                    continue;

                reason = $"След {trendDirection} тренд се е образувала компресия с намаляващи ATR/обем; пробивът е с повишен tick volume, нивото е издържало ретеста и има продължение. {volumeRatio!.Value.ToString("0.00", CultureInfo.InvariantCulture)}× средна активност.";
                return true;
            }
        }
        return false;
    }

    private static bool TryFindBreakoutRetest(
        MarketContext context,
        int lookback,
        int maxAge,
        double minimumVolumeRatio,
        out string direction,
        out string reason)
    {
        direction = "WAIT";
        reason = string.Empty;
        var bars = context.Bars;
        var first = Math.Max(lookback, bars.Length - maxAge - 2);
        var tolerance = context.Latest(context.Atr) * 0.25;

        for (var breakoutIndex = first; breakoutIndex < bars.Length - 2; breakoutIndex++)
        {
            var prior = context.RangeBefore(breakoutIndex, lookback);
            var volumeRatio = context.VolumeRatio(breakoutIndex, 20);
            if (volumeRatio is null || volumeRatio.Value < minimumVolumeRatio)
                continue;

            var bullishBreakout = (double)bars[breakoutIndex].Close > prior.High;
            var bearishBreakout = (double)bars[breakoutIndex].Close < prior.Low;
            if (!bullishBreakout && !bearishBreakout)
                continue;

            for (var retestIndex = breakoutIndex + 1; retestIndex < bars.Length - 1; retestIndex++)
            {
                var retest = bars[retestIndex];
                var held = bullishBreakout
                    ? (double)retest.Low <= prior.High + tolerance && (double)retest.Close >= prior.High
                    : (double)retest.High >= prior.Low - tolerance && (double)retest.Close <= prior.Low;
                if (!held)
                    continue;

                var confirmation = bars[^1];
                var confirmed = bullishBreakout
                    ? confirmation.Close > retest.High
                    : confirmation.Close < retest.Low;
                if (!confirmed)
                    continue;

                direction = bullishBreakout ? "BUY" : "SELL";
                reason = $"Пробивът е потвърден с tick volume {volumeRatio.Value.ToString("0.00", CultureInfo.InvariantCulture)}× спрямо средното и ретестът е задържал нивото.";
                return true;
            }
        }

        return false;
    }

    private static bool HasPullbackToEma(MarketContext context, int lookback)
    {
        var tolerance = context.Latest(context.Atr) * 0.35;
        var start = Math.Max(0, context.Bars.Length - lookback);
        for (var index = start; index < context.Bars.Length; index++)
        {
            var candle = context.Bars[index];
            if (Touches(candle, context.Ema20[index], tolerance) || Touches(candle, context.Ema50[index], tolerance))
                return true;
        }
        return false;
    }

    private static bool HasBullishStructureBreak(MarketContext context, int lookback, int fromIndex = -1)
    {
        var lastIndex = context.Bars.Length - 1;
        var start = Math.Max(0, fromIndex >= 0 ? fromIndex : lastIndex - lookback);
        if (start >= lastIndex)
            return false;
        var priorHigh = context.Bars.Skip(start).Take(lastIndex - start).Max(candle => candle.High);
        return context.Bars[lastIndex].Close > priorHigh && context.Bars[lastIndex].Close > context.Bars[lastIndex].Open;
    }

    private static bool HasBearishStructureBreak(MarketContext context, int lookback, int fromIndex = -1)
    {
        var lastIndex = context.Bars.Length - 1;
        var start = Math.Max(0, fromIndex >= 0 ? fromIndex : lastIndex - lookback);
        if (start >= lastIndex)
            return false;
        var priorLow = context.Bars.Skip(start).Take(lastIndex - start).Min(candle => candle.Low);
        return context.Bars[lastIndex].Close < priorLow && context.Bars[lastIndex].Close < context.Bars[lastIndex].Open;
    }

    private static bool HasBearishDivergence(MarketContext context, IReadOnlyList<int> pivots)
    {
        if (pivots.Count < 2)
            return false;
        var older = pivots[^2];
        var newer = pivots[^1];
        return context.Bars[newer].High > context.Bars[older].High &&
            context.Rsi[newer] < context.Rsi[older] - 2 &&
            context.MacdHistogram[newer] < context.MacdHistogram[older];
    }

    private static bool HasBullishDivergence(MarketContext context, IReadOnlyList<int> pivots)
    {
        if (pivots.Count < 2)
            return false;
        var older = pivots[^2];
        var newer = pivots[^1];
        return context.Bars[newer].Low < context.Bars[older].Low &&
            context.Rsi[newer] > context.Rsi[older] + 2 &&
            context.MacdHistogram[newer] > context.MacdHistogram[older];
    }

    private static IReadOnlyList<int> FindPivots(IReadOnlyList<Candle> bars, bool high, int lookback)
    {
        var start = Math.Max(2, bars.Count - lookback);
        var pivots = new List<int>();
        for (var index = start; index < bars.Count - 2; index++)
        {
            var value = high ? bars[index].High : bars[index].Low;
            var isPivot = high
                ? value > bars[index - 1].High && value > bars[index - 2].High &&
                  value >= bars[index + 1].High && value >= bars[index + 2].High
                : value < bars[index - 1].Low && value < bars[index - 2].Low &&
                  value <= bars[index + 1].Low && value <= bars[index + 2].Low;
            if (isPivot)
                pivots.Add(index);
        }
        return pivots;
    }

    private static bool Touches(Candle candle, double level, double tolerance) =>
        double.IsFinite(level) && (double)candle.Low <= level + tolerance && (double)candle.High >= level - tolerance;

    private static MarketContext? TryCreateContext(
        MarketDataResult result,
        string timeframe,
        out string message)
    {
        message = result.Message ?? "MT5 не върна пазарни данни.";
        if (result.Snapshot is null)
            return null;
        if (result.Freshness != MarketFreshness.Fresh)
        {
            message = result.Message ?? "Последната котировка от MT5 е остаряла.";
            return null;
        }

        var duration = Duration(timeframe);
        var now = DateTimeOffset.UtcNow;
        var quoteAge = now - result.Snapshot.UpdatedAtUtc;
        var maxQuoteAge = TimeSpan.FromTicks(Math.Max(
            TimeSpan.FromMinutes(10).Ticks,
            Duration(timeframe).Ticks * 2));
        if (quoteAge > maxQuoteAge || quoteAge < TimeSpan.FromMinutes(-1))
        {
            message = "Последната котировка от MT5 е остаряла или има невалиден времеви печат.";
            return null;
        }
        var bars = result.Snapshot.Candles
            .Where(IsValidCandle)
            .Where(candle => candle.TimeUtc + duration <= now)
            .OrderBy(candle => candle.TimeUtc)
            .ToArray();
        if (bars.Length < EmaTrendPeriod)
        {
            message = $"Налични са {bars.Length} затворени свещи; нужни са поне {EmaTrendPeriod} за EMA 200.";
            return null;
        }

        var closes = bars.Select(candle => (double)candle.Close).ToArray();
        var context = new MarketContext(
            result.Snapshot,
            timeframe,
            bars,
            EmaSeries(closes, EmaShortPeriod),
            EmaSeries(closes, EmaLongPeriod),
            EmaSeries(closes, EmaTrendPeriod),
            RsiSeries(closes, IndicatorPeriod),
            AtrSeries(bars, IndicatorPeriod),
            AdxSeries(bars, IndicatorPeriod),
            MacdHistogramSeries(closes, 12, 26, 9));
        if (!double.IsFinite(context.Latest(context.Ema200)) || !double.IsFinite(context.Latest(context.Adx)) ||
            !double.IsFinite(context.Latest(context.Rsi)) || !double.IsFinite(context.Latest(context.Atr)))
        {
            message = "Няма достатъчно валидни MT5 индикаторни стойности за оценката.";
            return null;
        }

        message = string.Empty;
        return context;
    }

    private static ScenarioAssessmentResult NoData(ScenarioDefinition definition, string timeframe, string reason)
    {
        var guidance = GetGuidance(definition);
        return new ScenarioAssessmentResult(
            definition.Id,
            definition.Name,
            timeframe,
            "Няма данни от MT5",
            "WAIT",
            reason,
            null,
            null,
            ExpectedOutcome: guidance.ExpectedOutcome,
            TraderAction: "Няма свежа пазарна оценка. Изчакай възстановяване на връзката с MT5 и не отваряй позиция по този сценарий без актуални данни.");
    }

    private static ScenarioAssessmentResult Pending(
        ScenarioDefinition definition,
        MarketContext context,
        string status,
        string signal,
        string reason)
    {
        var guidance = GetGuidance(definition);
        var setupDirection = signal is "BUY" or "SELL"
            ? signal
            : GetConditionalDirection(definition, context);
        var levels = CalculateTradeLevels(context, setupDirection);
        return new ScenarioAssessmentResult(
            definition.Id,
            definition.Name,
            context.Timeframe,
            status,
            signal,
            reason,
            context.Market.Price,
            context.Market.UpdatedAtUtc,
            levels?.Entry,
            levels?.StopLoss,
            levels?.TakeProfit,
            ExpectedOutcome: guidance.ExpectedOutcome,
            TraderAction: $"{guidance.WaitingAction} Условният план {setupDirection} използва актуалната котировка и затворените свещи от MT5; изчакай потвърждение преди вход.")
        {
            SetupDirection = levels is null ? null : setupDirection,
            RiskReward = levels is null ? null : 2m
        };
    }

    private static ScenarioAssessmentResult Confirmed(
        ScenarioDefinition definition,
        MarketContext context,
        string signal,
        string reason)
    {
        var levels = CalculateTradeLevels(context, signal);
        return new ScenarioAssessmentResult(
            definition.Id,
            definition.Name,
            context.Timeframe,
            "Потвърден сигнал",
            signal,
            reason,
            context.Market.Price,
            context.Market.UpdatedAtUtc,
            levels?.Entry,
            levels?.StopLoss,
            levels?.TakeProfit,
            ExpectedOutcome: GetGuidance(definition).ExpectedOutcome,
            TraderAction: $"{GetGuidance(definition).ConfirmedAction} Активен е сигнал {signal}; използвай показаните вход, SL и TP след проверка на риска. Не преследвай цената, ако входът вече е пропуснат.")
        {
            SetupDirection = levels is null ? null : signal,
            RiskReward = levels is null ? null : 2m
        };
    }

    private static string GetConditionalDirection(ScenarioDefinition definition, MarketContext context)
    {
        switch (definition.Id)
        {
            case "bull-trend-continuation":
            case "m5-upside-retest":
                return "BUY";
            case "bear-trend-continuation":
            case "m5-downside-retest":
                return "SELL";
            case "range-mean-reversion":
                return context.Price >= context.Latest(context.Ema20) ? "SELL" : "BUY";
            case "overextended-trend":
            {
                var distance = context.Price - context.Latest(context.Ema20);
                var atr = context.Latest(context.Atr);
                if (distance > atr * 1.5 && context.Latest(context.Rsi) >= 65)
                    return "SELL";
                if (distance < -atr * 1.5 && context.Latest(context.Rsi) <= 35)
                    return "BUY";
                break;
            }
        }

        return GetTrendDirection(context);
    }

    private static string GetTrendDirection(MarketContext context)
    {
        var fast = context.Latest(context.Ema20);
        var medium = context.Latest(context.Ema50);
        var slow = context.Latest(context.Ema200);
        if (context.Price >= slow && fast >= medium)
            return "BUY";
        if (context.Price < slow && fast < medium)
            return "SELL";
        if (fast >= medium)
            return "BUY";
        if (fast < medium)
            return "SELL";

        return context.Bars[^1].Close >= context.Bars[^2].Close ? "BUY" : "SELL";
    }

    private static ScenarioGuidance GetGuidance(ScenarioDefinition definition) =>
        GuidanceById.TryGetValue(definition.Id, out var guidance)
            ? guidance
            : new ScenarioGuidance(
                "При изпълнение на условията е възможно движение в посоката на потвърдения сигнал.",
                "Изчакай всички условия и структурно потвърждение преди реакция.",
                "След потвърждение използвай входа, SL и TP от оценката и спазвай предварително определения риск.");

    private static TradeLevels? CalculateTradeLevels(MarketContext context, string signal)
    {
        var atrValue = context.Latest(context.Atr);
        if (!double.IsFinite(atrValue) || atrValue <= 0 || context.Market.Price <= 0)
            return null;

        var atr = (decimal)atrValue;
        var isBuy = signal.Equals("BUY", StringComparison.OrdinalIgnoreCase);
        if (!isBuy && !signal.Equals("SELL", StringComparison.OrdinalIgnoreCase))
            return null;

        var entry = isBuy
            ? context.Market.Ask.GetValueOrDefault() > 0m ? context.Market.Ask!.Value : context.Market.Price
            : context.Market.Bid.GetValueOrDefault() > 0m ? context.Market.Bid!.Value : context.Market.Price;
        var lookback = context.Timeframe.Equals("M5", StringComparison.OrdinalIgnoreCase) ? 12 : 10;
        var recentBars = context.Bars.TakeLast(lookback).ToArray();
        if (recentBars.Length == 0)
            return null;

        var swingBuffer = atr * 0.2m;
        var minimumRisk = atr * 1.5m;
        decimal stopLoss;
        if (isBuy)
        {
            var swingStop = recentBars.Min(candle => candle.Low) - swingBuffer;
            stopLoss = Math.Min(entry - minimumRisk, swingStop);
        }
        else
        {
            var swingStop = recentBars.Max(candle => candle.High) + swingBuffer;
            stopLoss = Math.Max(entry + minimumRisk, swingStop);
        }

        var risk = Math.Abs(entry - stopLoss);
        if (risk <= 0m)
            return null;

        var takeProfit = isBuy ? entry + risk * 2m : entry - risk * 2m;
        return new TradeLevels(entry, stopLoss, takeProfit);
    }

    private static bool IsValidCandle(Candle candle) =>
        candle.Low <= Math.Min(candle.Open, candle.Close) &&
        candle.High >= Math.Max(candle.Open, candle.Close) &&
        candle.Low <= candle.High;

    private string GetSetting(string key, string fallback) =>
        string.IsNullOrWhiteSpace(configuration[key]) ? fallback.Trim() : configuration[key]!.Trim();

    private static string NormalizeTimeframe(string? value, string fallback)
    {
        var normalized = value?.Trim().ToUpperInvariant();
        return normalized is "M1" or "M5" or "M15" or "M30" or "H1" or "H4" or "D1"
            ? normalized
            : fallback;
    }

    public static string LowerConfirmationTimeframe(string timeframe) => NormalizeTimeframe(timeframe, "H1") switch
    {
        "M1" => "M1",
        "M5" => "M1",
        "M15" => "M5",
        "M30" => "M15",
        "H1" => "M5",
        "H4" => "H1",
        "D1" => "H4",
        _ => "M5"
    };

    private static TimeSpan Duration(string timeframe) => timeframe.ToUpperInvariant() switch
    {
        "M1" => TimeSpan.FromMinutes(1),
        "M5" => TimeSpan.FromMinutes(5),
        "M15" => TimeSpan.FromMinutes(15),
        "M30" => TimeSpan.FromMinutes(30),
        "H4" => TimeSpan.FromHours(4),
        "D1" => TimeSpan.FromDays(1),
        _ => TimeSpan.FromHours(1)
    };

    private static double[] EmaSeries(IReadOnlyList<double> values, int period)
    {
        var result = Enumerable.Repeat(double.NaN, values.Count).ToArray();
        if (values.Count < period)
            return result;
        var current = values.Take(period).Average();
        result[period - 1] = current;
        var multiplier = 2d / (period + 1d);
        for (var index = period; index < values.Count; index++)
        {
            current = (values[index] - current) * multiplier + current;
            result[index] = current;
        }
        return result;
    }

    private static double[] RsiSeries(IReadOnlyList<double> closes, int period)
    {
        var result = Enumerable.Repeat(double.NaN, closes.Count).ToArray();
        if (closes.Count <= period)
            return result;
        var gains = 0d;
        var losses = 0d;
        for (var index = 1; index <= period; index++)
        {
            var change = closes[index] - closes[index - 1];
            gains += Math.Max(change, 0d);
            losses += Math.Max(-change, 0d);
        }
        var averageGain = gains / period;
        var averageLoss = losses / period;
        result[period] = RsiValue(averageGain, averageLoss);
        for (var index = period + 1; index < closes.Count; index++)
        {
            var change = closes[index] - closes[index - 1];
            averageGain = (averageGain * (period - 1) + Math.Max(change, 0d)) / period;
            averageLoss = (averageLoss * (period - 1) + Math.Max(-change, 0d)) / period;
            result[index] = RsiValue(averageGain, averageLoss);
        }
        return result;
    }

    private static double RsiValue(double averageGain, double averageLoss) => averageLoss <= 0
        ? averageGain <= 0 ? 50 : 100
        : 100 - 100 / (1 + averageGain / averageLoss);

    private static double[] AtrSeries(IReadOnlyList<Candle> bars, int period)
    {
        var result = Enumerable.Repeat(double.NaN, bars.Count).ToArray();
        if (bars.Count < period)
            return result;
        var ranges = TrueRanges(bars);
        var current = ranges.Take(period).Average();
        result[period - 1] = current;
        for (var index = period; index < bars.Count; index++)
        {
            current = (current * (period - 1) + ranges[index]) / period;
            result[index] = current;
        }
        return result;
    }

    private static double[] AdxSeries(IReadOnlyList<Candle> bars, int period)
    {
        var adx = Enumerable.Repeat(double.NaN, bars.Count).ToArray();
        if (bars.Count < period * 2)
            return adx;

        var trueRanges = new double[bars.Count];
        var positiveMovement = new double[bars.Count];
        var negativeMovement = new double[bars.Count];
        for (var index = 1; index < bars.Count; index++)
        {
            var upMove = (double)(bars[index].High - bars[index - 1].High);
            var downMove = (double)(bars[index - 1].Low - bars[index].Low);
            positiveMovement[index] = upMove > downMove && upMove > 0 ? upMove : 0;
            negativeMovement[index] = downMove > upMove && downMove > 0 ? downMove : 0;
            trueRanges[index] = Math.Max((double)(bars[index].High - bars[index].Low), Math.Max(
                Math.Abs((double)(bars[index].High - bars[index - 1].Close)),
                Math.Abs((double)(bars[index].Low - bars[index - 1].Close))));
        }

        var smoothedRange = trueRanges.Skip(1).Take(period).Sum();
        var smoothedPositive = positiveMovement.Skip(1).Take(period).Sum();
        var smoothedNegative = negativeMovement.Skip(1).Take(period).Sum();
        var dx = Enumerable.Repeat(double.NaN, bars.Count).ToArray();
        for (var index = period; index < bars.Count; index++)
        {
            if (index > period)
            {
                smoothedRange = smoothedRange - smoothedRange / period + trueRanges[index];
                smoothedPositive = smoothedPositive - smoothedPositive / period + positiveMovement[index];
                smoothedNegative = smoothedNegative - smoothedNegative / period + negativeMovement[index];
            }
            if (smoothedRange <= 0)
                continue;
            var plusDi = 100 * smoothedPositive / smoothedRange;
            var minusDi = 100 * smoothedNegative / smoothedRange;
            var total = plusDi + minusDi;
            dx[index] = total <= 0 ? 0 : 100 * Math.Abs(plusDi - minusDi) / total;
        }

        var firstAdxIndex = period * 2 - 1;
        var initial = dx.Skip(period).Take(period).Where(double.IsFinite).ToArray();
        if (initial.Length < period)
            return adx;
        var currentAdx = initial.Average();
        adx[firstAdxIndex] = currentAdx;
        for (var index = firstAdxIndex + 1; index < bars.Count; index++)
        {
            if (double.IsFinite(dx[index]))
            {
                currentAdx = (currentAdx * (period - 1) + dx[index]) / period;
                adx[index] = currentAdx;
            }
        }
        return adx;
    }

    private static double[] MacdHistogramSeries(IReadOnlyList<double> closes, int fast, int slow, int signal)
    {
        var result = Enumerable.Repeat(double.NaN, closes.Count).ToArray();
        var fastEma = EmaSeries(closes, fast);
        var slowEma = EmaSeries(closes, slow);
        var macd = Enumerable.Repeat(double.NaN, closes.Count).ToArray();
        for (var index = slow - 1; index < closes.Count; index++)
            macd[index] = fastEma[index] - slowEma[index];

        var firstSignalIndex = slow + signal - 2;
        if (closes.Count <= firstSignalIndex)
            return result;
        var currentSignal = macd.Skip(slow - 1).Take(signal).Average();
        result[firstSignalIndex] = macd[firstSignalIndex] - currentSignal;
        var multiplier = 2d / (signal + 1d);
        for (var index = firstSignalIndex + 1; index < closes.Count; index++)
        {
            currentSignal = (macd[index] - currentSignal) * multiplier + currentSignal;
            result[index] = macd[index] - currentSignal;
        }
        return result;
    }

    private static double[] TrueRanges(IReadOnlyList<Candle> bars)
    {
        var ranges = new double[bars.Count];
        for (var index = 0; index < bars.Count; index++)
        {
            ranges[index] = index == 0
                ? (double)(bars[index].High - bars[index].Low)
                : Math.Max((double)(bars[index].High - bars[index].Low), Math.Max(
                    Math.Abs((double)(bars[index].High - bars[index - 1].Close)),
                    Math.Abs((double)(bars[index].Low - bars[index - 1].Close))));
        }
        return ranges;
    }

    private sealed record ScenarioDefinition(string Id, string Name);
    private sealed record ScenarioGuidance(string ExpectedOutcome, string WaitingAction, string ConfirmedAction);
    private sealed record TradeLevels(decimal Entry, decimal StopLoss, decimal TakeProfit);

    private sealed class MarketContext(
        MarketSnapshot market,
        string timeframe,
        Candle[] bars,
        double[] ema20,
        double[] ema50,
        double[] ema200,
        double[] rsi,
        double[] atr,
        double[] adx,
        double[] macdHistogram)
    {
        public MarketSnapshot Market { get; } = market;
        public string Timeframe { get; } = timeframe;
        public Candle[] Bars { get; } = bars;
        public double[] Ema20 { get; } = ema20;
        public double[] Ema50 { get; } = ema50;
        public double[] Ema200 { get; } = ema200;
        public double[] Rsi { get; } = rsi;
        public double[] Atr { get; } = atr;
        public double[] Adx { get; } = adx;
        public double[] MacdHistogram { get; } = macdHistogram;
        public double Price => (double)Market.Price;

        public double Latest(IReadOnlyList<double> values) => values.Count == 0 ? double.NaN : values[^1];

        public double Slope(IReadOnlyList<double> values, int barsBack)
        {
            var previousIndex = Math.Max(0, values.Count - 1 - barsBack);
            return values.Count == 0 ? double.NaN : values[^1] - values[previousIndex];
        }

        public double SlopeAt(IReadOnlyList<double> values, int index, int barsBack)
        {
            if (values.Count == 0 || index < 0 || index >= values.Count)
                return double.NaN;
            var previousIndex = Math.Max(0, index - barsBack);
            return values[index] - values[previousIndex];
        }

        public double AtrRatioAt(int index, int lookback)
        {
            if (index < 1 || index >= Atr.Length)
                return double.NaN;
            var start = Math.Max(0, index - lookback);
            var baseline = Atr.Skip(start).Take(index - start).Where(double.IsFinite).ToArray();
            var average = baseline.Length == 0 ? double.NaN : baseline.Average();
            return average > 0 && double.IsFinite(Atr[index]) ? Atr[index] / average : double.NaN;
        }

        public double? AverageVolumeBefore(int endExclusive, int lookback)
        {
            var end = Math.Clamp(endExclusive, 0, Bars.Length);
            var start = Math.Max(0, end - lookback);
            var volumes = Bars.Skip(start).Take(end - start)
                .Select(candle => candle.TickVolume).Where(volume => volume > 0).ToArray();
            return volumes.Length < Math.Max(3, lookback / 2) ? null : volumes.Average();
        }

        public (double High, double Low, double Width) RangeBeforeLast(int lookback) =>
            RangeBefore(Bars.Length - 1, lookback);

        public (double High, double Low, double Width) RangeBefore(int index, int lookback)
        {
            var start = Math.Max(0, index - lookback);
            var count = Math.Max(0, index - start);
            if (count == 0)
                return (double.NaN, double.NaN, double.NaN);
            var high = Bars.Skip(start).Take(count).Max(candle => (double)candle.High);
            var low = Bars.Skip(start).Take(count).Min(candle => (double)candle.Low);
            return (high, low, high - low);
        }

        public double AtrRatio(int lookback)
        {
            var average = AverageRecentAtr(lookback, excludeLatest: true);
            return average <= 0 ? double.NaN : Latest(Atr) / average;
        }

        public double AverageRecentAtr(int lookback, bool excludeLatest = false)
        {
            var end = Atr.Length - (excludeLatest ? 1 : 0);
            var values = Atr.Take(end).Where(double.IsFinite).TakeLast(lookback).ToArray();
            return values.Length == 0 ? double.NaN : values.Average();
        }

        public double? VolumeRatio(int index, int lookback)
        {
            if (index < lookback || Bars[index].TickVolume <= 0)
                return null;
            var baseline = Bars.Skip(index - lookback).Take(lookback)
                .Select(candle => candle.TickVolume).Where(volume => volume > 0).ToArray();
            if (baseline.Length < Math.Max(5, lookback / 2))
                return null;
            return Bars[index].TickVolume / baseline.Average();
        }

        public bool MacdDeclining(int index) => index >= 2 &&
            double.IsFinite(MacdHistogram[index]) && double.IsFinite(MacdHistogram[index - 2]) &&
            MacdHistogram[index] < MacdHistogram[index - 2];

        public bool MacdRising(int index) => index >= 2 &&
            double.IsFinite(MacdHistogram[index]) && double.IsFinite(MacdHistogram[index - 2]) &&
            MacdHistogram[index] > MacdHistogram[index - 2];

        public bool MacdContracting() => MacdHistogram.Length >= 4 &&
            double.IsFinite(MacdHistogram[^1]) && double.IsFinite(MacdHistogram[^2]) &&
            Math.Abs(MacdHistogram[^1]) < Math.Abs(MacdHistogram[^2]);
    }
}
