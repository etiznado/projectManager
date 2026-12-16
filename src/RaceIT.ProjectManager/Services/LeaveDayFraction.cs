using System.Numerics;
using RaceIT.ProjectManager.Domain;

namespace RaceIT.ProjectManager.Services;

// Ledger arithmetic stays rational until a decimal is needed for display.
internal readonly record struct LeaveDayFraction(BigInteger Numerator, BigInteger Denominator)
{
    internal static LeaveDayFraction Balance(IEnumerable<LeaveDayMovement> movements)
    {
        var balance = new LeaveDayFraction(0, 1);
        foreach (var movement in movements)
        {
            var sign = movement.Direction == LeaveDayDirection.Credit ? 1 : -1;
            var amount = movement.FractionDenominator is long denominator
                ? new LeaveDayFraction(movement.FractionNumerator!.Value, denominator)
                : new LeaveDayFraction((long)(movement.Days * 100m), 100);
            balance = balance.Add(sign * amount.Numerator, amount.Denominator);
        }
        return balance;
    }

    internal LeaveDayFraction Add(BigInteger numerator, BigInteger denominator)
    {
        var n = Numerator * denominator + numerator * Denominator;
        var d = Denominator * denominator;
        var gcd = BigInteger.GreatestCommonDivisor(n, d);
        return new(n / gcd, d / gcd);
    }

    internal string Format()
    {
        var gcd = BigInteger.GreatestCommonDivisor(Numerator, Denominator);
        var denominator = Denominator / gcd;
        var numerator = Numerator / gcd;
        var remainder = denominator;
        while (remainder % 2 == 0) remainder /= 2;
        while (remainder % 5 == 0) remainder /= 5;
        if (remainder != 1) return $"{numerator}/{denominator}";
        var whole = BigInteger.DivRem(BigInteger.Abs(numerator), denominator, out remainder);
        var value = (numerator.Sign < 0 ? "-" : "") + whole.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (remainder.IsZero) return value;
        var digits = new System.Text.StringBuilder(value).Append('.');
        while (!remainder.IsZero)
            digits.Append((int)BigInteger.DivRem(remainder * 10, denominator, out remainder));
        return digits.ToString();
    }

    internal decimal ToDecimal()
    {
        var integral = BigInteger.DivRem(Numerator, Denominator, out var remainder);
        // Long division also handles denominators larger than System.Decimal.
        var result = (decimal)integral;
        var place = 1m;
        for (int digit = 0; digit < 28 && !remainder.IsZero; digit++)
        {
            place /= 10m;
            var part = BigInteger.DivRem(remainder * 10, Denominator, out remainder);
            result += (decimal)part * place;
        }
        return result;
    }
}
