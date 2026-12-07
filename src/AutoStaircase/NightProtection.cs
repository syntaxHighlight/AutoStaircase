using System;
using System.Globalization;

namespace AutoStaircase;

internal static class NightProtection
{
    internal const int DefaultTime = 2530;

    internal static bool IsDue(int timeOfDay, int? cutoff) => cutoff is int time && timeOfDay >= time;

    internal static bool IsValid(int? time) => time is not int value
        || (value is >= 600 and <= 2550 && value % 100 <= 50 && value % 10 == 0);

    internal static string Format(int? time) => time is int value
        ? FormattableString.Invariant($"{value / 100 % 24:00}:{value % 100:00}") : "";

    internal static bool TryParse(string text, out int? time)
    {
        time = null;
        text = text.Trim();
        if (text.Length == 0)
            return true;

        int gameTime;
        if (text.Length is 3 or 4 && int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int value))
            gameTime = value;
        else if (TimeOnly.TryParseExact(text, ["H:mm", "HH:mm"], CultureInfo.InvariantCulture,
            DateTimeStyles.None, out TimeOnly clock))
            gameTime = clock.Hour * 100 + clock.Minute;
        else
            return false;

        // The game represents the hours after midnight as 24xx and 25xx.
        if (gameTime < 600)
            gameTime += 2400;
        if (!IsValid(gameTime))
            return false;

        time = gameTime;
        return true;
    }
}
