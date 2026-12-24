namespace DocuPatch.Engine;

/// <summary>OPC relationships are relative to the owning part, not the word folder.</summary>
public static class PackagePaths
{
    private static readonly Uri Root = new("https://docupatch-package.invalid/");
    /// <summary>The part a relationship target names. A target that is not a valid URI is returned as written; it names no part.</summary>
    public static string Resolve(string sourcePart, string target) =>
        Uri.TryCreate(new Uri(Root, sourcePart), target, out var resolved)
            ? Uri.UnescapeDataString(resolved.AbsolutePath.TrimStart('/'))
            : target;

    public static string Relative(string sourcePart, string targetPart) =>
        new Uri(Root, sourcePart).MakeRelativeUri(new Uri(Root, targetPart)).ToString();

    public static string Relationships(string partPath)
    {
        var slash = partPath.LastIndexOf('/');
        var directory = slash < 0 ? "" : partPath[..(slash + 1)];
        return $"{directory}_rels/{partPath[(slash + 1)..]}.rels";
    }

    /// <summary>
    /// Canonical form for comparing OPC part names or ZIP item names: percent-encoding decoded,
    /// no leading slash, case-folded (OPC part-name equivalence is ASCII case-insensitive).
    /// </summary>
    public static string NormalizePartName(string partName)
    {
        string decoded;
        try { decoded = Uri.UnescapeDataString(partName); }
        catch (UriFormatException) { decoded = partName; }
        return decoded.Replace('\\', '/').TrimStart('/').ToUpperInvariant();
    }

    public static bool SamePartName(string left, string right) =>
        string.Equals(NormalizePartName(left), NormalizePartName(right), StringComparison.Ordinal);

    public static string SourcePart(string relationshipsPath)
    {
        if (relationshipsPath == "_rels/.rels") return "";
        var slash = relationshipsPath.LastIndexOf('/');
        var directory = slash < 0 ? "" : relationshipsPath[..(slash + 1)];
        if (directory.EndsWith("_rels/", StringComparison.Ordinal)) directory = directory[..^6];
        return directory + relationshipsPath[(slash + 1)..^5];
    }
}
