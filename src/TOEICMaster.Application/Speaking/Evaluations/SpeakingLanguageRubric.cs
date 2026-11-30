namespace TOEICMaster.Application.Speaking.Evaluations;

public static class SpeakingLanguageRubric
{
    public static void Validate(SpeakingLanguageResult result, SpeakingLanguageWork work)
    {
        var expected = work.Items.Select(item => item.Position).ToHashSet();
        if (string.IsNullOrWhiteSpace(result.Summary) || result.Summary.Length > 2_000 ||
            result.Strengths.Count > 5 || result.Improvements.Count > 5 ||
            result.Strengths.Concat(result.Improvements).Any(text => string.IsNullOrWhiteSpace(text) || text.Length > 400) ||
            result.Items.Count != expected.Count || !result.Items.Select(item => item.Position).ToHashSet().SetEquals(expected) ||
            result.Items.Any(item => item.GrammarScore is < 0 or > 100 || item.VocabularyScore is < 0 or > 100 ||
                                     item.RelevanceScore is < 0 or > 100 || string.IsNullOrWhiteSpace(item.Feedback) ||
                                     item.Feedback.Length > 1_500 || item.SuggestedResponse.Length > 1_500))
            throw new SpeakingEvaluatorException("INVALID_RESPONSE",
                "The AI evaluation service returned an invalid response. The system will retry.", true);
    }
}
