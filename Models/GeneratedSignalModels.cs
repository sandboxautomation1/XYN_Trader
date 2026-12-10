using System.Text.Json.Serialization;

namespace XYN_Trader.Models;

public sealed record GeneratedSignalCandidate(
    string SignalId,
    string Symbol,
    string Timeframe,
    DateTimeOffset TimestampUtc,
    string Direction,
    string Status,
    int HorizonHours,
    decimal EntryLow,
    decimal EntryHigh,
    decimal StopLoss,
    decimal Tp1,
    decimal Tp2,
    decimal Tp3,
    decimal Tp1RiskReward,
    decimal Tp2RiskReward,
    decimal Tp3RiskReward,
    int ZoneTouchCount,
    decimal Adx14,
    string PolicyVersion,
    string PolicySha256,
    double? ModelProbabilityPositiveOutcome = null,
    double? ModelRawProbabilityPositiveOutcome = null,
    int? ModelOutcomeHorizonHours = null,
    string? ModelVersion = null,
    string? ModelCalibrationMethod = null,
    bool? ModelIsCalibrated = null,
    string? EntryOrderType = null,
    decimal? EntryPrice = null,
    double? ModelExpectedValueGrossR = null,
    double? ModelExpectedDurationHours = null,
    string? ModelExpectedValueMethod = null);

public sealed record CandidateGeneratorResponse(
    string Symbol,
    string Timeframe,
    DateTimeOffset GeneratedAtUtc,
    DateTimeOffset AsOfUtc,
    int HorizonHours,
    string PolicyVersion,
    string PolicySha256,
    string ModelStatus,
    bool IsStale,
    IReadOnlyList<GeneratedSignalCandidate> Candidates,
    string Message,
    int? ModelOutcomeHorizonHours = null);

public sealed record CandidateGenerationResult(
    bool Available,
    string? Symbol,
    string? Timeframe,
    DateTimeOffset? GeneratedAtUtc,
    DateTimeOffset? AsOfUtc,
    int? HorizonHours,
    string? PolicyVersion,
    string? PolicySha256,
    string? ModelStatus,
    int? ModelOutcomeHorizonHours,
    bool IsStale,
    IReadOnlyList<GeneratedSignalCandidate> Candidates,
    string Message)
{
    public static CandidateGenerationResult Unavailable(string message) =>
        new(false, null, null, null, null, null, null, null, null, null, false, [], message);

    public static CandidateGenerationResult From(CandidateGeneratorResponse response) =>
        new(
            true,
            response.Symbol,
            response.Timeframe,
            response.GeneratedAtUtc,
            response.AsOfUtc,
            response.HorizonHours,
            response.PolicyVersion,
            response.PolicySha256,
            response.ModelStatus,
            response.ModelOutcomeHorizonHours,
            response.IsStale,
            response.Candidates,
            response.Message);
}

public sealed record LearningIngestResponse(
    [property: JsonPropertyName("accepted_candles")] int AcceptedCandles,
    [property: JsonPropertyName("changed_candles")] int ChangedCandles,
    [property: JsonPropertyName("skipped_open_candles")] int SkippedOpenCandles,
    [property: JsonPropertyName("stored_candles")] int StoredCandles,
    [property: JsonPropertyName("training_scheduled")] bool TrainingScheduled);

public sealed record ProbabilityThresholdValidation(
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("message")] string Message,
    [property: JsonPropertyName("model_version")] string? ModelVersion,
    [property: JsonPropertyName("validation_periods")] int ValidationPeriods,
    [property: JsonPropertyName("baseline_precision")] double? BaselinePrecision,
    [property: JsonPropertyName("cost_assumptions")] ProbabilityThresholdCostAssumptions? CostAssumptions,
    [property: JsonPropertyName("thresholds")] IReadOnlyList<ProbabilityThresholdResult> Thresholds);

public sealed record ProbabilityThresholdCostAssumptions(
    [property: JsonPropertyName("spread_price")] double? SpreadPrice,
    [property: JsonPropertyName("commission_r")] double? CommissionR,
    [property: JsonPropertyName("slippage_price_per_side")] double? SlippagePricePerSide);

public sealed record ProbabilityThresholdResult(
    [property: JsonPropertyName("probability_threshold")] double ProbabilityThreshold,
    [property: JsonPropertyName("selected_signals")] int SelectedSignals,
    [property: JsonPropertyName("coverage_percent")] double CoveragePercent,
    [property: JsonPropertyName("precision")] double Precision,
    [property: JsonPropertyName("precision_lower_95")] double PrecisionLower95,
    [property: JsonPropertyName("net_expectancy_r")] double NetExpectancyR,
    [property: JsonPropertyName("profitable_periods")] int ProfitablePeriods,
    [property: JsonPropertyName("validation_periods")] int ValidationPeriods);

public sealed record LearningHorizonStatus(
    [property: JsonPropertyName("training_state")] string TrainingState,
    [property: JsonPropertyName("candidate_rows")] int CandidateRows,
    [property: JsonPropertyName("matured_labels")] int MaturedLabels,
    [property: JsonPropertyName("positive_labels")] int PositiveLabels,
    [property: JsonPropertyName("minimum_labels")] int MinimumLabels,
    [property: JsonPropertyName("dataset_sha256")] string? DatasetSha256,
    [property: JsonPropertyName("candidate_artifact")] string? CandidateArtifact,
    [property: JsonPropertyName("model_version")] string? ModelVersion,
    [property: JsonPropertyName("holdout_auc")] double? HoldoutAuc,
    [property: JsonPropertyName("holdout_brier_score")] double? HoldoutBrierScore,
    [property: JsonPropertyName("baseline_brier_score")] double? BaselineBrierScore,
    [property: JsonPropertyName("beats_prevalence_baseline_brier")] bool? BeatsPrevalenceBaselineBrier,
    [property: JsonPropertyName("message")] string Message,
    [property: JsonPropertyName("calibration_method")] string CalibrationMethod = "none",
    [property: JsonPropertyName("is_calibrated")] bool IsCalibrated = false,
    [property: JsonPropertyName("calibration_rows")] int CalibrationRows = 0,
    [property: JsonPropertyName("raw_holdout_brier_score")] double? RawHoldoutBrierScore = null,
    [property: JsonPropertyName("raw_holdout_expected_calibration_error")] double? RawHoldoutExpectedCalibrationError = null,
    [property: JsonPropertyName("holdout_expected_calibration_error")] double? HoldoutExpectedCalibrationError = null,
    [property: JsonPropertyName("activation_eligible")] bool ActivationEligible = false,
    [property: JsonPropertyName("activation_reason")] string? ActivationReason = null,
    [property: JsonPropertyName("active_model_version")] string? ActiveModelVersion = null,
    [property: JsonPropertyName("expected_value_method")] string? ExpectedValueMethod = null,
    [property: JsonPropertyName("expected_value_holdout_rmse_r")] double? ExpectedValueHoldoutRmseR = null,
    [property: JsonPropertyName("holdout_return_baseline_rmse_r")] double? HoldoutReturnBaselineRmseR = null,
    [property: JsonPropertyName("holdout_return_rmse_r")] double? HoldoutReturnRmseR = null,
    [property: JsonPropertyName("holdout_formula_ev_rmse_r")] double? HoldoutFormulaEvRmseR = null,
    [property: JsonPropertyName("expected_value_holdout_r2")] double? ExpectedValueHoldoutR2 = null,
    [property: JsonPropertyName("active_threshold_validation")] ProbabilityThresholdValidation? ActiveThresholdValidation = null,
    [property: JsonPropertyName("candidate_threshold_validation")] ProbabilityThresholdValidation? CandidateThresholdValidation = null);

public sealed record LearningCandidateRecommendation(
    [property: JsonPropertyName("horizon")] string Horizon,
    [property: JsonPropertyName("model_version")] string ModelVersion,
    [property: JsonPropertyName("holdout_auc")] double HoldoutAuc,
    [property: JsonPropertyName("holdout_brier_score")] double HoldoutBrierScore,
    [property: JsonPropertyName("baseline_brier_score")] double BaselineBrierScore,
    [property: JsonPropertyName("brier_skill_score")] double BrierSkillScore,
    [property: JsonPropertyName("calibration_method")] string CalibrationMethod,
    [property: JsonPropertyName("is_calibrated")] bool IsCalibrated,
    [property: JsonPropertyName("matured_labels")] int MaturedLabels,
    [property: JsonPropertyName("positive_labels")] int PositiveLabels,
    [property: JsonPropertyName("holdout_expected_calibration_error")] double? HoldoutExpectedCalibrationError = null,
    [property: JsonPropertyName("raw_holdout_brier_score")] double? RawHoldoutBrierScore = null,
    [property: JsonPropertyName("calibration_rows")] int? CalibrationRows = null,
    [property: JsonPropertyName("expected_value_method")] string? ExpectedValueMethod = null,
    [property: JsonPropertyName("expected_value_holdout_rmse_r")] double? ExpectedValueHoldoutRmseR = null,
    [property: JsonPropertyName("holdout_return_baseline_rmse_r")] double? HoldoutReturnBaselineRmseR = null,
    [property: JsonPropertyName("expected_value_holdout_r2")] double? ExpectedValueHoldoutR2 = null,
    [property: JsonPropertyName("reliability_diagram")] ReliabilityDiagram? ReliabilityDiagram = null,
    [property: JsonPropertyName("threshold_validation")] ProbabilityThresholdValidation? ThresholdValidation = null);

public sealed record ReliabilityDiagram(
    [property: JsonPropertyName("binning")] string Binning,
    [property: JsonPropertyName("bin_count")] int BinCount,
    [property: JsonPropertyName("raw")] IReadOnlyList<ReliabilityBin> Raw,
    [property: JsonPropertyName("calibrated")] IReadOnlyList<ReliabilityBin> Calibrated);

public sealed record ReliabilityBin(
    [property: JsonPropertyName("bin_index")] int BinIndex,
    [property: JsonPropertyName("lower_bound")] double LowerBound,
    [property: JsonPropertyName("upper_bound")] double UpperBound,
    [property: JsonPropertyName("sample_count")] int SampleCount,
    [property: JsonPropertyName("mean_predicted_probability")] double? MeanPredictedProbability,
    [property: JsonPropertyName("observed_positive_rate")] double? ObservedPositiveRate);

public sealed record LearningCandidateActivationRequest(
    [property: JsonPropertyName("approvedBy")] string ApprovedBy,
    [property: JsonPropertyName("horizon")] string? Horizon = null);

public sealed record LearningCandidateActivationReceipt(
    [property: JsonPropertyName("horizon")] string Horizon,
    [property: JsonPropertyName("modelVersion")] string ModelVersion,
    [property: JsonPropertyName("approvedBy")] string ApprovedBy,
    [property: JsonPropertyName("promotedAtUtc")] DateTimeOffset PromotedAtUtc,
    [property: JsonPropertyName("archivedPreviousArtifact")] string? ArchivedPreviousArtifact);

public sealed record LearningStatusSnapshot(
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("symbol")] string Symbol,
    [property: JsonPropertyName("candle_interval")] string CandleInterval,
    [property: JsonPropertyName("stored_candles")] int StoredCandles,
    [property: JsonPropertyName("maximum_stored_candles")] int MaximumStoredCandles,
    [property: JsonPropertyName("last_ingest_utc")] DateTimeOffset? LastIngestUtc,
    [property: JsonPropertyName("last_cycle_utc")] DateTimeOffset? LastCycleUtc,
    [property: JsonPropertyName("last_error")] string? LastError,
    [property: JsonPropertyName("active_models")] IReadOnlyList<string> ActiveModels,
    [property: JsonPropertyName("approval_required")] bool ApprovalRequired,
    [property: JsonPropertyName("candidate_count")] int? CandidateCount,
    [property: JsonPropertyName("horizons")] IReadOnlyDictionary<string, LearningHorizonStatus> Horizons,
    [property: JsonPropertyName("stored_outcome_candles")] int StoredOutcomeCandles = 0,
    [property: JsonPropertyName("maximum_stored_outcome_candles")] int MaximumStoredOutcomeCandles = 0,
    [property: JsonPropertyName("recommended_candidate")] LearningCandidateRecommendation? RecommendedCandidate = null,
    [property: JsonPropertyName("recommended_candidates")] IReadOnlyList<LearningCandidateRecommendation>? RecommendedCandidates = null,
    [property: JsonPropertyName("historical_backfill_days")] IReadOnlyDictionary<string, int>? HistoricalBackfillDays = null);

public sealed record LearningStatusResult(
    bool Available,
    LearningStatusSnapshot? Status,
    string Message)
{
    public static LearningStatusResult Unavailable(string message) => new(false, null, message);

    public static LearningStatusResult From(LearningStatusSnapshot status) =>
        new(true, status, "Обучителният статус е наличен.");
}

public sealed record LearningCandidateActivationResult(
    bool Available,
    LearningCandidateActivationReceipt? Activation,
    string Message)
{
    public static LearningCandidateActivationResult Unavailable(string message) => new(false, null, message);

    public static LearningCandidateActivationResult From(LearningCandidateActivationReceipt activation) =>
        new(true, activation, "Кандидатът е активиран.");
}
