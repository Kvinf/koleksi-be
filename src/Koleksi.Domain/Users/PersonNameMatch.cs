namespace Koleksi.Domain.Users;

/// <summary>
/// Decides whether the name on an identity card and the name a bank holds for an account are the same person.
/// </summary>
/// <remarks>
/// <para>
/// A bank prints a name in capitals, drops punctuation, sometimes leaves out a title, and some banks cut a long name
/// short. A card carries the full legal name. So the rule is deliberately a little forgiving about those four things and
/// nothing else: it compares the letters only (ASCII, because <c>InvariantGlobalization</c> is on and nothing here may
/// depend on ICU), ignores titles, ignores the order of the words, and accepts a bank name that is a cut-off start of
/// the card name. A name with a different word in it does not match.
/// </para>
/// <para>
/// The cut-off allowance needs at least <see cref="MinTruncatedLength"/> letters, so a short fragment such as "BUDI"
/// cannot match "BUDI SANTOSO" by being a prefix; it must also be the same words, which only a cut-off in the last word
/// can explain.
/// </para>
/// </remarks>
public static class PersonNameMatch
{
    /// <summary>The fewest letters a bank name may have to be accepted as a truncated form of a longer card name.</summary>
    public const int MinTruncatedLength = 12;

    private static readonly HashSet<string> Titles = new(StringComparer.Ordinal)
    {
        "H", "HJ", "HAJI", "HAJJAH", "DR", "DRS", "DRA", "IR", "PROF", "BPK", "IBU", "TN", "NY", "NN", "MR", "MRS", "MS",
        "SE", "SH", "SKOM", "SPD", "ST", "MM", "MSI", "MKOM",
    };

    /// <summary>The words of a name: upper-case ASCII letters only, titles removed, in the order given.</summary>
    public static IReadOnlyList<string> Words(string? name)
    {
        var words = new List<string>();
        if (string.IsNullOrWhiteSpace(name))
        {
            return words;
        }

        var current = new System.Text.StringBuilder();
        void Flush()
        {
            if (current.Length > 0)
            {
                var word = current.ToString();
                if (!Titles.Contains(word))
                {
                    words.Add(word);
                }

                current.Clear();
            }
        }

        foreach (var c in name)
        {
            if (char.IsAsciiLetter(c))
            {
                current.Append(char.ToUpperInvariant(c));
            }
            else if (c is '.' or '\'')
            {
                // "S.Kom." is one word; "O'Brien" is one word.
                continue;
            }
            else
            {
                Flush();
            }
        }

        Flush();
        return words;
    }

    /// <summary>Whether <paramref name="nameOnId"/> and <paramref name="nameAtBank"/> are the same name under the rule above.</summary>
    public static bool Matches(string? nameOnId, string? nameAtBank)
    {
        var id = Words(nameOnId);
        var bank = Words(nameAtBank);
        if (id.Count == 0 || bank.Count == 0)
        {
            return false;
        }

        if (id.Order(StringComparer.Ordinal).SequenceEqual(bank.Order(StringComparer.Ordinal), StringComparer.Ordinal))
        {
            return true;
        }

        // A bank that cuts the name short keeps the order and loses the end of the last word(s).
        var idJoined = string.Concat(id);
        var bankJoined = string.Concat(bank);
        return bankJoined.Length >= MinTruncatedLength
            && bankJoined.Length < idJoined.Length
            && idJoined.StartsWith(bankJoined, StringComparison.Ordinal);
    }
}
