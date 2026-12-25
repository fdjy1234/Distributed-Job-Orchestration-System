using Cronos;

namespace SkiJobControl.Console.Services;

public static class CronSchedule
{
    /// <summary>The first time after <paramref name="afterUtc"/> at which the schedule runs.</summary>
    /// <exception cref="ArgumentException">The expression or time zone is invalid, or it never runs (e.g. February 30). The message is meant for the user.</exception>
    public static DateTime Next(string cron, string timeZone, DateTime afterUtc)
    {
        CronExpression expression;
        try { expression = CronExpression.Parse(cron, CronFormat.Standard); }
        catch (CronFormatException ex) { throw new ArgumentException($"Cron: {ex.Message}", ex); }

        if (!TimeZoneInfo.TryFindSystemTimeZoneById(timeZone, out var zone)) throw new ArgumentException($"TimeZone: '{timeZone}' is unknown; use e.g. UTC or Asia/Taipei.");

        return expression.GetNextOccurrence(afterUtc, zone) ?? throw new ArgumentException("Cron: this expression never runs.");
    }
}
