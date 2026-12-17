using TOEICMaster.Application.Speaking.Evaluations;
using TOEICMaster.Domain.Entities;
using TOEICMaster.Tests.TestDoubles;

namespace TOEICMaster.Tests.Application.Speaking;

public sealed class SpeakingEvaluationScoringTests
{
    [Theory]
    [InlineData(1, 3)]
    [InlineData(2, 3)]
    [InlineData(3, 3)]
    [InlineData(4, 3)]
    [InlineData(5, 5)]
    public void Task_scales_follow_the_toeic_speaking_rating_scales(int part, int maximum) =>
        Assert.Equal(maximum, SpeakingEvaluationScoring.MaxRawScore(part));

    [Theory]
    [InlineData(1, 90, 100d, 0, 0, 0, 93)]
    [InlineData(1, 95, 10d, 0, 0, 0, 10)]
    [InlineData(1, 90, 0d, 0, 0, 0, 0)]
    [InlineData(2, 50, null, 100, 100, 100, 80)]
    [InlineData(3, 100, null, 50, 50, 0, 50)]
    [InlineData(5, 60, null, 70, 80, 90, 75)]
    public void Quality_weights_pronunciation_and_language_by_part(int part, double pronunciation,
        double? completeness, int grammar, int vocabulary, int relevance, double expected) =>
        Assert.Equal(expected, SpeakingEvaluationScoring.QualityScore(part, pronunciation, completeness, grammar,
            vocabulary, relevance), 6);

    [Theory]
    [InlineData(1, 50, null, 2)]
    [InlineData(2, 16, 90, 0)]
    [InlineData(3, 84, 90, 3)]
    [InlineData(5, 90, 90, 5)]
    [InlineData(5, 90, 39, 1)]
    [InlineData(5, 10, 39, 1)]
    [InlineData(5, 9, 10, 0)]
    public void Raw_scores_round_and_cap_off_topic_answers(int part, double quality, int? relevance, int expected) =>
        Assert.Equal(expected, SpeakingEvaluationScoring.RawScore(part, quality, relevance));

    [Theory]
    [InlineData(5, 29, 1)]
    [InlineData(5, 30, 5)]
    [InlineData(2, 14, 1)]
    [InlineData(2, 15, 3)]
    [InlineData(3, 3, 3)]
    public void Too_short_sustained_answers_earn_at_most_one_point(int part, int words, int expected) =>
        Assert.Equal(expected, SpeakingEvaluationScoring.RawScore(part, 100, 90, words));

    [Theory]
    [InlineData(40, 80)]
    [InlineData(50, 100)]
    [InlineData(70, 140)]
    [InlineData(83, 170)]
    [InlineData(90, 180)]
    [InlineData(100, 200)]
    public void A_single_answer_estimate_follows_its_criteria_instead_of_the_rounded_task_score(int criteria,
        int expected) =>
        Assert.Equal(expected, SpeakingEvaluationScoring.EstimatedScore([Scored(1, 2, criteria)]));

    [Fact]
    public void The_estimate_weights_answers_by_their_maximum_and_counts_missing_ones_as_zero()
    {
        var items = Enumerable.Range(1, 11).Select(position => Scored(position, position == 11 ? 5 : 3, 100)).ToArray();
        Assert.Equal(200, SpeakingEvaluationScoring.EstimatedScore(items));

        items[10] = SpeakingEvaluationItem.Unscorable(Guid.NewGuid(), 11, 5, SpeakingRecognitionStatus.NoRecording, 5);
        // 30 of 35 weighted points → 171.4 of 200.
        Assert.Equal(170, SpeakingEvaluationScoring.EstimatedScore(items));
        Assert.Equal(0, SpeakingEvaluationScoring.EstimatedScore([]));
    }

    [Fact]
    public void The_estimate_keeps_the_one_point_cap_and_the_share_of_the_passage_read()
    {
        Assert.Equal(70, SpeakingEvaluationScoring.EstimatedScore([Scored(1, 2, 100, transcript: "A man.")]));
        Assert.Equal(40, SpeakingEvaluationScoring.EstimatedScore([Scored(1, 5, 100, relevance: 39)]));
        Assert.Equal(60, SpeakingEvaluationScoring.EstimatedScore([Scored(1, 1, 100, completeness: 30)]));
    }

    private static SpeakingEvaluationItem Scored(int position, int part, int criteria, int? relevance = null,
        double? completeness = null, string transcript = FakeSpeechAssessor.SustainedAnswer)
    {
        var readAloud = part == 1;
        var item = SpeakingEvaluationItem.Recognized(Guid.NewGuid(), position, part, transcript, 10, criteria, criteria,
            completeness, criteria, criteria, "[]", SpeakingEvaluationScoring.MaxRawScore(part));
        // The estimate must come from the criteria, so the task score is deliberately unrelated.
        item.ApplyLanguageScores(readAloud ? null : criteria, readAloud ? null : criteria,
            readAloud ? null : relevance ?? criteria, 0, "ok", null);
        return item;
    }

    [Theory]
    [InlineData("Attention, shoppers! The store closes in thirty minutes.",
        "attention shoppers the store closes in thirty minutes", 100)]
    [InlineData("The store closes in thirty minutes.", "the store closes in minutes", 83.3)]
    [InlineData("The store closes soon.", "uh the the store um closes soon", 100)]
    [InlineData("Please don't run.", "please do not run", 66.7)]
    [InlineData("Read this.", "", 0)]
    public void Reading_completeness_counts_passage_words_spoken_in_order(string passage, string spoken,
        double expected) =>
        Assert.Equal(expected, SpeakingEvaluationScoring.ReadingCompleteness(passage, spoken));
}
