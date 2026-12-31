using System;
using System.Collections.Generic;
using System.Linq;
using LeadRadar.Core.Domain;

namespace LeadRadar.Core.Scoring;

/// <summary>
/// Single labeled benchmark scenario used to verify scoring precision, recall, and offer routing in CI.
/// </summary>
public sealed record GoldenSignalCase(
    string CaseId,
    string Description,
    bool ExpectedQualify,
    OfferTrack? ExpectedOfferTrack,
    IReadOnlyList<RawSignal> Signals);

/// <summary>
/// Per-case evaluation outcome produced by <see cref="GoldenEvalRunner"/>.
/// </summary>
public sealed record GoldenCaseResult(
    string CaseId,
    bool ExpectedQualify,
    bool ActualQualify,
    int ActualScore,
    bool IsExcluded,
    OfferTrack? ExpectedOfferTrack,
    OfferTrack ActualOfferTrack,
    bool Passed,
    string? FailureReason);

/// <summary>
/// Aggregated precision, recall, false-positive, and offer-routing report for a benchmark suite.
/// </summary>
public sealed record GoldenEvalReport(
    int TotalCases,
    int TruePositives,
    int TrueNegatives,
    int FalsePositives,
    int FalseNegatives,
    double Precision,
    double Recall,
    double OfferAccuracy,
    bool Passed,
    IReadOnlyList<GoldenCaseResult> Results);

/// <summary>
/// Deterministic precision/recall evaluator for verifying <see cref="IcpScoringEngine"/> against a golden dataset.
/// </summary>
public static class GoldenEvalRunner
{
    /// <summary>
    /// Runs every benchmark case and checks quality thresholds (0 false positives, &gt;= 95% recall, &gt;= 90% offer accuracy).
    /// </summary>
    public static GoldenEvalReport Run(
        IcpScoringEngine engine,
        IReadOnlyList<GoldenSignalCase> cases,
        int minQualifyingScore = 45)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(cases);

        var results = new List<GoldenCaseResult>(cases.Count);
        int tp = 0, tn = 0, fp = 0, fn = 0;
        int offerExpectedCount = 0, offerMatchedCount = 0;

        foreach (var item in cases)
        {
            var (score, offer) = engine.Evaluate(item.Signals);
            var actualQualify = !score.IsExcluded && score.Total >= minQualifyingScore;
            string? failure = null;

            if (item.ExpectedQualify && actualQualify)
            {
                tp++;
            }
            else if (!item.ExpectedQualify && !actualQualify)
            {
                tn++;
            }
            else if (!item.ExpectedQualify && actualQualify)
            {
                fp++;
                failure = $"False positive: scored {score.Total} (expected < {minQualifyingScore} or excluded).";
            }
            else
            {
                fn++;
                failure = $"False negative: scored {score.Total} (excluded={score.IsExcluded}, expected >= {minQualifyingScore}).";
            }

            if (item.ExpectedQualify && item.ExpectedOfferTrack.HasValue)
            {
                offerExpectedCount++;
                if (offer == item.ExpectedOfferTrack.Value)
                {
                    offerMatchedCount++;
                }
                else
                {
                    failure ??= $"Offer mismatch: expected {item.ExpectedOfferTrack.Value}, got {offer}.";
                }
            }

            results.Add(new GoldenCaseResult(
                item.CaseId,
                item.ExpectedQualify,
                actualQualify,
                score.Total,
                score.IsExcluded,
                item.ExpectedOfferTrack,
                offer,
                failure is null,
                failure));
        }

        var precision = (tp + fp) == 0 ? 1.0 : (double)tp / (tp + fp);
        var recall = (tp + fn) == 0 ? 1.0 : (double)tp / (tp + fn);
        var offerAccuracy = offerExpectedCount == 0 ? 1.0 : (double)offerMatchedCount / offerExpectedCount;
        var passed = cases.Count > 0 && fp == 0 && recall >= 0.95 && offerAccuracy >= 0.90;

        return new GoldenEvalReport(
            TotalCases: cases.Count,
            TruePositives: tp,
            TrueNegatives: tn,
            FalsePositives: fp,
            FalseNegatives: fn,
            Precision: precision,
            Recall: recall,
            OfferAccuracy: offerAccuracy,
            Passed: passed,
            Results: results);
    }
}
