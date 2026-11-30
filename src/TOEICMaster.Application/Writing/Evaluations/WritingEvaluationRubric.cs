namespace TOEICMaster.Application.Writing.Evaluations;

public static class WritingEvaluationRubric
{
    public static WritingEvaluatorResult NormalizeAndValidate(WritingEvaluatorResult result, WritingEvaluationWork work)
    {
        var normalized = result with
        {
            Summary = LimitText(result.Summary, 2_000),
            Strengths = result.Strengths.Select(item => LimitText(item, 400)).ToArray(),
            Improvements = result.Improvements.Select(item => LimitText(item, 400)).ToArray(),
            Feedback = result.Feedback.Select(item => item with
            {
                Feedback = LimitText(item.Feedback, 1_500),
                SuggestedRevision = LimitText(item.SuggestedRevision, 1_500)
            }).ToArray()
        };
        if (string.IsNullOrWhiteSpace(normalized.Summary) || normalized.Strengths.Count > 5 ||
            normalized.Improvements.Count > 5 || normalized.Feedback.Count != work.Answers.Count ||
            normalized.Strengths.Any(string.IsNullOrWhiteSpace) || normalized.Improvements.Any(string.IsNullOrWhiteSpace) ||
            normalized.Feedback.Select(item => item.QuestionPosition).Distinct().Count() != normalized.Feedback.Count ||
            normalized.Feedback.Any(item => !work.Answers.Any(answer => answer.Position == item.QuestionPosition) ||
                item.CriterionScore is < 0 or > 5 || item.CriterionScore > MaxRawScore(work.Answers.Single(answer =>
                    answer.Position == item.QuestionPosition).Part) ||
                string.IsNullOrWhiteSpace(item.Feedback) || string.IsNullOrWhiteSpace(item.SuggestedRevision)))
            throw new WritingEvaluatorException("INVALID_RESPONSE", "The AI evaluation service returned an invalid result.", true);
        return normalized;
    }

    private static string LimitText(string value, int maximum)
    {
        value = value.Trim();
        if (value.Length <= maximum)
            return value;
        var end = maximum - 1;
        var boundary = value.LastIndexOfAny(['.', '!', '?', '\n'], end - 1, end);
        if (boundary >= maximum / 2)
            end = boundary + 1;
        if (char.IsHighSurrogate(value[end - 1]))
            end--;
        return value[..end].TrimEnd() + "\u2026";
    }

    internal static int MaxRawScore(int part) => part switch
    {
        1 => 3,
        2 => 4,
        3 => 5,
        _ => throw new WritingEvaluatorException("INVALID_RESPONSE", "Invalid Writing question data.", false)
    };
}
