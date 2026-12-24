using System.Globalization;
using System.Xml.Linq;
using DocuPatch.Exceptions;

namespace DocuPatch.Engine;

/// <summary>
/// Structural check of an Office Math (OMML) fragment against the content models of ECMA-376 Part 1
/// §22.1 (shared-math.xsd) before it is inserted. Word refuses to open a document whose math breaks
/// these rules (m:t outside m:r, a fraction without m:den, an unknown element), so anything outside
/// the schema is rejected with the element's path instead of being written.
/// </summary>
public static class OmmlValidator
{
    private static readonly XNamespace M = Namespaces.M;
    private static readonly XNamespace W = Namespaces.W;

    /// <summary>One item of a sequence content model: any of the names, between min and max times.</summary>
    private sealed record Particle(string[] Names, int Min, int Max);

    private static Particle Opt(params string[] names) => new(names, 0, 1);
    private static Particle One(params string[] names) => new(names, 1, 1);
    private static Particle Many(int min, params string[] names) => new(names, min, int.MaxValue);

    /// <summary>EG_OMathMathElements: the math objects allowed in m:oMath and every argument.</summary>
    public static readonly string[] MathElements =
    [
        "acc", "bar", "box", "borderBox", "d", "eqArr", "f", "func", "groupChr", "limLow", "limUpp", "m",
        "nary", "phant", "rad", "sPre", "sSub", "sSubSup", "sSup", "r"
    ];

    // CT_OMathArg (e, num, den, fName, lim, sub, sup, deg): argPr?, math elements*, ctrlPr?
    private static readonly Particle[] Argument = [Opt("argPr"), Many(0, MathElements), Opt("ctrlPr")];

    private static Particle[] Props(params string[] names) =>
        names.Select(name => Opt(name)).Append(Opt("ctrlPr")).ToArray();

    /// <summary>Content model of every m: element with element content (property leaves are in <see cref="Leaves"/>).</summary>
    private static readonly Dictionary<string, Particle[]> Models = new(StringComparer.Ordinal)
    {
        ["oMathPara"] = [Opt("oMathParaPr"), Many(1, "oMath")],
        ["oMathParaPr"] = [Opt("jc")],
        ["oMath"] = [Many(0, MathElements)],
        ["e"] = Argument, ["num"] = Argument, ["den"] = Argument, ["fName"] = Argument, ["lim"] = Argument,
        ["sub"] = Argument, ["sup"] = Argument, ["deg"] = Argument,
        ["argPr"] = [Opt("argSz")],
        ["acc"] = [Opt("accPr"), One("e")],
        ["accPr"] = Props("chr"),
        ["bar"] = [Opt("barPr"), One("e")],
        ["barPr"] = Props("pos"),
        ["box"] = [Opt("boxPr"), One("e")],
        ["boxPr"] = Props("opEmu", "noBreak", "diff", "brk", "aln"),
        ["borderBox"] = [Opt("borderBoxPr"), One("e")],
        ["borderBoxPr"] = Props("hideTop", "hideBot", "hideLeft", "hideRight", "strikeH", "strikeV", "strikeBLTR", "strikeTLBR"),
        ["d"] = [Opt("dPr"), Many(1, "e")],
        ["dPr"] = Props("begChr", "sepChr", "endChr", "grow", "shp"),
        ["eqArr"] = [Opt("eqArrPr"), Many(1, "e")],
        ["eqArrPr"] = Props("baseJc", "maxDist", "objDist", "rSpRule", "rSp"),
        ["f"] = [Opt("fPr"), One("num"), One("den")],
        ["fPr"] = Props("type"),
        ["func"] = [Opt("funcPr"), One("fName"), One("e")],
        ["funcPr"] = Props(),
        ["groupChr"] = [Opt("groupChrPr"), One("e")],
        ["groupChrPr"] = Props("chr", "pos", "vertJc"),
        ["limLow"] = [Opt("limLowPr"), One("e"), One("lim")],
        ["limLowPr"] = Props(),
        ["limUpp"] = [Opt("limUppPr"), One("e"), One("lim")],
        ["limUppPr"] = Props(),
        ["m"] = [Opt("mPr"), Many(1, "mr")],
        ["mPr"] = Props("baseJc", "plcHide", "rSpRule", "cGpRule", "rSp", "cSp", "cGp", "mcs"),
        ["mcs"] = [Many(1, "mc")],
        ["mc"] = [Opt("mcPr")],
        ["mcPr"] = [Opt("count"), Opt("mcJc")],
        ["mr"] = [Many(1, "e")],
        ["nary"] = [Opt("naryPr"), One("sub"), One("sup"), One("e")],
        ["naryPr"] = Props("chr", "limLoc", "grow", "subHide", "supHide"),
        ["phant"] = [Opt("phantPr"), One("e")],
        ["phantPr"] = Props("show", "zeroWid", "zeroAsc", "zeroDesc", "transp"),
        ["rad"] = [Opt("radPr"), One("deg"), One("e")],
        ["radPr"] = Props("degHide"),
        ["sPre"] = [Opt("sPrePr"), One("sub"), One("sup"), One("e")],
        ["sPrePr"] = Props(),
        ["sSub"] = [Opt("sSubPr"), One("e"), One("sub")],
        ["sSubPr"] = Props(),
        ["sSubSup"] = [Opt("sSubSupPr"), One("e"), One("sub"), One("sup")],
        ["sSubSupPr"] = Props("alnScr"),
        ["sSup"] = [Opt("sSupPr"), One("e"), One("sup")],
        ["sSupPr"] = Props(),
        // CT_RPR (math run properties): lit?, (nor | (scr?, sty?))?, brk?, aln?
        ["rPr"] = [Opt("lit"), Opt("nor"), Opt("scr"), Opt("sty"), Opt("brk"), Opt("aln")],
    };

    private enum ValueKind { OnOff, Char, Enum, Integer }

    private sealed record Leaf(ValueKind Kind, string[]? Values = null, int MinValue = 0, int MaxValue = 0, string Attribute = "val");

    private static readonly Leaf OnOff = new(ValueKind.OnOff);
    private static readonly Leaf Char = new(ValueKind.Char);
    private static Leaf Enum(params string[] values) => new(ValueKind.Enum, values);
    private static Leaf Integer(int min, int max) => new(ValueKind.Integer, MinValue: min, MaxValue: max);

    /// <summary>Empty property elements and the m:val each one takes.</summary>
    private static readonly Dictionary<string, Leaf> Leaves = new(StringComparer.Ordinal)
    {
        ["chr"] = Char, ["begChr"] = Char, ["sepChr"] = Char, ["endChr"] = Char,
        ["opEmu"] = OnOff, ["noBreak"] = OnOff, ["diff"] = OnOff, ["aln"] = OnOff,
        ["hideTop"] = OnOff, ["hideBot"] = OnOff, ["hideLeft"] = OnOff, ["hideRight"] = OnOff,
        ["strikeH"] = OnOff, ["strikeV"] = OnOff, ["strikeBLTR"] = OnOff, ["strikeTLBR"] = OnOff,
        ["grow"] = OnOff, ["maxDist"] = OnOff, ["objDist"] = OnOff, ["plcHide"] = OnOff,
        ["subHide"] = OnOff, ["supHide"] = OnOff, ["show"] = OnOff, ["zeroWid"] = OnOff, ["zeroAsc"] = OnOff,
        ["zeroDesc"] = OnOff, ["transp"] = OnOff, ["degHide"] = OnOff, ["alnScr"] = OnOff, ["lit"] = OnOff, ["nor"] = OnOff,
        ["pos"] = Enum("top", "bot"), ["vertJc"] = Enum("top", "bot"),
        ["shp"] = Enum("centered", "match"),
        ["type"] = Enum("bar", "skw", "lin", "noBar"),
        ["limLoc"] = Enum("undOvr", "subSup"),
        ["baseJc"] = Enum("inline", "top", "center", "bottom", "inside", "outside"),
        ["mcJc"] = Enum("left", "center", "right", "inside", "outside"),
        ["jc"] = Enum("left", "right", "center", "centerGroup"),
        ["scr"] = Enum("roman", "script", "fraktur", "double-struck", "sans-serif", "monospace"),
        ["sty"] = Enum("p", "b", "i", "bi"),
        ["rSpRule"] = Integer(0, 4), ["cGpRule"] = Integer(0, 4),
        ["rSp"] = Integer(0, int.MaxValue), ["cSp"] = Integer(0, int.MaxValue), ["cGp"] = Integer(0, int.MaxValue),
        ["count"] = Integer(1, 255), ["argSz"] = Integer(-2, 2),
        ["brk"] = new Leaf(ValueKind.Integer, MinValue: 1, MaxValue: 255, Attribute: "alnAt"),
    };

    private static readonly HashSet<string> OnOffValues = new(StringComparer.Ordinal) { "on", "off", "true", "false", "1", "0" };

    /// <summary>Validates an m:oMath or m:oMathPara element; throws with the offending path on the first violation.</summary>
    public static void Validate(XElement math)
    {
        if (math.Name != M + "oMath" && math.Name != M + "oMathPara")
            throw Invalid(math, "the root must be m:oMath or m:oMathPara");
        ValidateElement(math, math.Name.LocalName);
        if (!math.DescendantsAndSelf(M + "oMath").All(o => o.HasElements))
            throw Invalid(math, "an equation (m:oMath) has no content");
    }

    private static void ValidateElement(XElement element, string path)
    {
        if (element.Name.Namespace != M)
            throw Invalid(path, $"{Describe(element)} is not allowed here; math content uses only m: elements (w:rPr is allowed in m:r and m:ctrlPr)");
        var name = element.Name.LocalName;

        if (name == "r") { ValidateRun(element, path); return; }
        if (name == "ctrlPr") { ValidateControlProperties(element, path); return; }
        if (Leaves.TryGetValue(name, out var leaf) && !Models.ContainsKey(name)) { ValidateLeaf(element, leaf, path); return; }
        if (!Models.TryGetValue(name, out var model))
            throw Invalid(path, $"unknown math element m:{name}");

        ValidateAttributes(element, path);
        RejectText(element, path);
        MatchSequence(element, model, path);
        foreach (var child in element.Elements())
            ValidateElement(child, $"{path}/{Describe(child)}");
    }

    /// <summary>CT_R: m:rPr?, w:rPr?, m:t* (the text of a math run).</summary>
    private static void ValidateRun(XElement run, string path)
    {
        ValidateAttributes(run, path);
        RejectText(run, path);
        var children = run.Elements().ToList();
        var index = 0;
        if (index < children.Count && children[index].Name == M + "rPr")
            ValidateElement(children[index++], $"{path}/m:rPr");
        if (index < children.Count && children[index].Name == W + "rPr")
            ValidateWordRunProperties(children[index++], $"{path}/w:rPr");
        for (; index < children.Count; index++)
        {
            var child = children[index];
            if (child.Name != M + "t")
                throw Invalid(path, $"{Describe(child)} is not allowed in a math run; m:r holds m:rPr, w:rPr, then m:t text, in that order");
            if (child.HasElements)
                throw Invalid($"{path}/m:t", "m:t holds text only");
            if (child.Attributes().Any(a => !a.IsNamespaceDeclaration && a.Name != XNamespace.Xml + "space"))
                throw Invalid($"{path}/m:t", "m:t takes no attributes other than xml:space");
            RunBuilder.ValidateText(child.Value, "Math text");
        }
    }

    /// <summary>CT_CtrlPr: the formatting of a math object's control character, given as w:rPr.</summary>
    private static void ValidateControlProperties(XElement control, string path)
    {
        ValidateAttributes(control, path);
        RejectText(control, path);
        var children = control.Elements().ToList();
        if (children.Count > 1 || children.Any(c => c.Name != W + "rPr"))
            throw Invalid(path, "m:ctrlPr may contain only one w:rPr");
        if (children.Count == 1)
            ValidateWordRunProperties(children[0], $"{path}/w:rPr");
    }

    /// <summary>Word run properties inside math: known CT_RPr elements, put in schema order.</summary>
    private static void ValidateWordRunProperties(XElement properties, string path)
    {
        RejectText(properties, path);
        foreach (var child in properties.Elements())
        {
            if (child.Name.Namespace != W || OoxmlOrder.IndexOf(child.Name, OoxmlOrder.RunProperties) < 0 ||
                child.Name.LocalName is "ins" or "del" or "moveFrom" or "moveTo" or "rPrChange")
                throw Invalid(path, $"{Describe(child)} is not a run property allowed in math");
        }
        OoxmlOrder.Sort(properties, OoxmlOrder.RunProperties);
    }

    private static void ValidateLeaf(XElement element, Leaf leaf, string path)
    {
        if (element.HasElements || !string.IsNullOrWhiteSpace(element.Value))
            throw Invalid(path, $"m:{element.Name.LocalName} is a property and must be empty (its value goes in m:{leaf.Attribute})");
        var other = element.Attributes().FirstOrDefault(a => !a.IsNamespaceDeclaration && a.Name != M + leaf.Attribute);
        if (other != null)
            throw Invalid(path, $"attribute {other.Name.LocalName} is not allowed; use m:{leaf.Attribute}");
        var value = element.Attribute(M + leaf.Attribute)?.Value;
        if (value == null)
        {
            if (leaf.Kind is ValueKind.OnOff || element.Name.LocalName == "brk") return;
            throw Invalid(path, $"m:{element.Name.LocalName} requires m:{leaf.Attribute}");
        }
        var valid = leaf.Kind switch
        {
            ValueKind.OnOff => OnOffValues.Contains(value),
            // ST_Char is at most one character; empty means "no character", which Word writes for a
            // one-sided delimiter such as the brace of a piecewise function (<m:endChr m:val=""/>).
            ValueKind.Char => value.Length <= 1 || (value.Length == 2 && char.IsSurrogatePair(value[0], value[1])),
            ValueKind.Enum => leaf.Values!.Contains(value, StringComparer.Ordinal),
            _ => int.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number) &&
                 number >= leaf.MinValue && number <= leaf.MaxValue
        };
        if (!valid)
            throw Invalid(path, $"m:{leaf.Attribute}=\"{value}\" is not valid for m:{element.Name.LocalName}" + leaf.Kind switch
            {
                ValueKind.OnOff => " (use on, off, true, false, 1, or 0)",
                ValueKind.Char => " (use a single character, or \"\" for none)",
                ValueKind.Enum => $" (use {string.Join(", ", leaf.Values!)})",
                _ => $" (use a whole number from {leaf.MinValue} to {leaf.MaxValue})"
            });
    }

    private static void ValidateAttributes(XElement element, string path)
    {
        var attribute = element.Attributes().FirstOrDefault(a => !a.IsNamespaceDeclaration);
        if (attribute != null)
            throw Invalid(path, $"attribute {attribute.Name.LocalName} is not allowed on m:{element.Name.LocalName}");
    }

    private static void RejectText(XElement element, string path)
    {
        if (element.Nodes().OfType<XText>().Any(t => !string.IsNullOrWhiteSpace(t.Value)))
            throw Invalid(path, $"text directly inside m:{element.Name.LocalName} is not allowed; put text in <m:r><m:t>...</m:t></m:r>");
    }

    /// <summary>Greedy match of the children against a sequence model (the math models are deterministic).</summary>
    private static void MatchSequence(XElement element, Particle[] model, string path)
    {
        var children = element.Elements().ToList();
        var index = 0;
        foreach (var particle in model)
        {
            var count = 0;
            while (index < children.Count && count < particle.Max && children[index].Name.Namespace == M &&
                   particle.Names.Contains(children[index].Name.LocalName))
            {
                index++;
                count++;
            }
            if (count < particle.Min)
                throw Invalid(path, $"m:{element.Name.LocalName} requires {string.Join(" or ", particle.Names.Select(n => "m:" + n))}" +
                                    (index < children.Count ? $" before {Describe(children[index])}" : ""));
        }
        if (index < children.Count)
            throw Invalid(path, $"{Describe(children[index])} is not allowed here; m:{element.Name.LocalName} contains " +
                                string.Join(", ", model.Select(p => (p.Names.Length > 4 ? "math elements" : string.Join("|", p.Names.Select(n => "m:" + n))) +
                                                                    (p.Min == 0 ? (p.Max == 1 ? "?" : "*") : p.Max == 1 ? "" : "+"))) + ", in that order");
    }

    private static string Describe(XElement element) =>
        element.Name.Namespace == M ? $"m:{element.Name.LocalName}"
        : element.Name.Namespace == W ? $"w:{element.Name.LocalName}"
        : $"{{{element.Name.NamespaceName}}}{element.Name.LocalName}";

    private static InvalidCommandException Invalid(XElement element, string message) => Invalid(Describe(element), message);

    private static InvalidCommandException Invalid(string path, string message) => new(
        $"Invalid OMML at {path}: {message}",
        "Example: <m:oMath><m:f><m:num><m:r><m:t>1</m:t></m:r></m:num><m:den><m:r><m:t>2</m:t></m:r></m:den></m:f></m:oMath>. " +
        "Text always goes in <m:r><m:t>...</m:t></m:r>; see ECMA-376 Part 1 §22.1 for each math object's required parts.");
}
