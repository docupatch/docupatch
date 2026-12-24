using System.Globalization;
using System.Security.Cryptography;

namespace DocuPatch.Engine;

/// <summary>
/// Generates Word-compatible w14:paraId and w14:textId values.
/// Microsoft defines these as positive ST_LongHexNumber values below 0x80000000.
/// </summary>
public static class WordIdGenerator
{
    public static string GenerateUnique(ISet<string> usedIds)
    {
        ArgumentNullException.ThrowIfNull(usedIds);

        string id;
        do
        {
            id = RandomNumberGenerator
                .GetInt32(1, int.MaxValue)
                .ToString("X8", CultureInfo.InvariantCulture);
        } while (!usedIds.Add(id));

        return id;
    }

    /// <summary>
    /// True for a w14:paraId Word accepts: an 8-digit hexadecimal ST_LongHexNumber greater than 0 and
    /// less than 0x80000000. Word replaces other values, so they cannot serve as stable targets.
    /// </summary>
    public static bool IsValidParaId(string id) =>
        id.Length == 8 &&
        uint.TryParse(id, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var value) &&
        value is > 0 and < 0x80000000;
}
