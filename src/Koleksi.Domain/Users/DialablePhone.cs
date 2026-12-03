namespace Koleksi.Domain.Users;

/// <summary>
/// The one definition of "a number a courier can dial", shared by a saved profile address and by the
/// address typed at checkout, so the two cannot drift apart.
/// </summary>
public static class DialablePhone
{
    public const int MinDigits = 8;
    public const int MaxDigits = 15;

    /// <summary>
    /// Optional leading <c>+</c>, then 8 to 15 digits, ignoring spaces, dashes and brackets. Letters,
    /// punctuation and anything else make it invalid: a courier cannot book a pickup or delivery to it,
    /// and the buyer would only find out after paying.
    /// </summary>
    public static bool IsValid(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var digits = 0;
        var first = true;
        foreach (var c in value.Trim())
        {
            if (char.IsAsciiDigit(c))
            {
                digits++;
            }
            else if (!(c is ' ' or '-' or '(' or ')' || (first && c == '+')))
            {
                return false;
            }

            first = false;
        }

        return digits is >= MinDigits and <= MaxDigits;
    }
}
