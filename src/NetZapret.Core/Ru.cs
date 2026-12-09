namespace NetZapret.Core;

/// <summary>Склонение русских существительных по числу.</summary>
public static class Ru
{
    /// <summary>Выбирает форму слова для числа (1 — <paramref name="one"/>, 2–4 — <paramref name="few"/>, 0/5+ — <paramref name="many"/>).</summary>
    public static string Plural(int count, string one, string few, string many)
    {
        int abs = Math.Abs(count);
        int mod100 = abs % 100;

        if (mod100 is >= 11 and <= 14)
            return many;

        return (abs % 10) switch
        {
            1 => one,
            2 or 3 or 4 => few,
            _ => many,
        };
    }

    /// <summary>Форматирует число со словом в нужном падеже через обычный пробел.</summary>
    public static string Count(int count, string one, string few, string many) =>
        $"{count} {Plural(count, one, few, many)}";
}
