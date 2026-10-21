using MusicQuiz.Domain;

namespace MusicQuiz.Services;

public static class StatisticsService
{
    public static void RecordBuzz(PlayerStatistics s, TimeSpan reaction)
    {
        s.QueueEntries++;
        s.TotalReactionMilliseconds += reaction.TotalMilliseconds;
        s.MinReactionMilliseconds = Math.Min(s.MinReactionMilliseconds ?? double.MaxValue, reaction.TotalMilliseconds);
    }
    public static void RecordAnswer(PlayerStatistics s, bool correct, int points)
    {
        s.Score = checked(s.Score + (correct ? points : -points));
        if (correct) { s.CorrectAnswers++; s.TotalPointsWon = checked(s.TotalPointsWon + points); }
        else { s.IncorrectAnswers++; s.TotalPointsLost = checked(s.TotalPointsLost + points); }
    }
}
