using System.Text;
using System.Xml.Linq;

namespace DocuPatch.Engine;

/// <summary>
/// Linear text for Office Math (OMML) equations, shared by the explore views ([EQUATION: …] markers)
/// and by find/replace error messages. The form is a readable approximation, not a round-trippable
/// syntax: superscripts as <c>^</c>, subscripts as <c>_</c>, fractions as <c>num/den</c> (operands
/// with operators are parenthesized), radicals as <c>√(x)</c>, delimiters with their own characters.
/// </summary>
public static class MathText
{
    private static readonly XNamespace M = Namespaces.M;

    /// <summary>Linear text of an m:oMath or m:oMathPara element (equations of a math paragraph joined by "; ").</summary>
    public static string Linearize(XElement math)
    {
        if (math.Name == M + "oMathPara")
            return string.Join("; ", math.Elements(M + "oMath").Select(Linearize).Where(text => text.Length > 0));
        return Content(math).Trim();
    }

    /// <summary>Concatenated m:t text of an equation, as it appears with no structure (e.g. "a2+b2=c2").</summary>
    public static string RawText(XElement math) => string.Concat(math.Descendants(M + "t").Select(t => t.Value));

    /// <summary>Equations owned by a paragraph (not by a nested text-box paragraph).</summary>
    public static IEnumerable<XElement> Equations(XElement paragraph) =>
        paragraph.Descendants().Where(element =>
            (element.Name == M + "oMath" && element.Parent?.Name != M + "oMathPara" || element.Name == M + "oMathPara") &&
            !element.Ancestors().Any(ancestor => ancestor.Name == M + "oMath" || ancestor.Name == M + "oMathPara") &&
            element.Ancestors(Namespaces.W + "p").FirstOrDefault() == paragraph);

    /// <summary>
    /// Whether <paramref name="find"/> occurs in the paragraph once its equations are counted as text (raw m:t
    /// text, the linear form, or the explore marker). Used to explain a failed find instead of TEXT_NOT_FOUND.
    /// </summary>
    public static bool FindTouchesEquation(XElement paragraph, string find)
    {
        var equations = Equations(paragraph).ToHashSet();
        if (equations.Count == 0 || find.Length == 0) return false;

        var renderings = new Func<XElement, string>[] { RawText, Linearize, math => $"[EQUATION: {Linearize(math)}]" };
        foreach (var render in renderings)
        {
            var text = new StringBuilder();
            foreach (var element in paragraph.Descendants())
            {
                if (equations.Contains(element)) { text.Append(render(element)); continue; }
                if (element.Name == Namespaces.W + "t" &&
                    !element.Ancestors().Any(equations.Contains) &&
                    element.Ancestors(Namespaces.W + "p").FirstOrDefault() == paragraph)
                    text.Append(element.Value);
            }
            if (text.ToString().Contains(find, StringComparison.Ordinal)) return true;
        }
        return false;
    }

    private static string Content(XElement container)
    {
        var text = new StringBuilder();
        foreach (var child in container.Elements())
            text.Append(Node(child));
        return text.ToString();
    }

    private static string Node(XElement element)
    {
        if (element.Name.Namespace != M)
        {
            // Word content inside math (e.g. w:r in m:r is not used; text boxes and runs are rare) carries no math text.
            return "";
        }

        switch (element.Name.LocalName)
        {
            case "r":
                return string.Concat(element.Elements(M + "t").Select(t => t.Value));
            case "t":
                return element.Value;
            case "sSup":
                return Group(Part(element, "e")) + "^" + Group(Part(element, "sup"));
            case "sSub":
                return Group(Part(element, "e")) + "_" + Group(Part(element, "sub"));
            case "sSubSup":
                return Group(Part(element, "e")) + "_" + Group(Part(element, "sub")) + "^" + Group(Part(element, "sup"));
            case "sPre":
                return "_" + Group(Part(element, "sub")) + "^" + Group(Part(element, "sup")) + Group(Part(element, "e"));
            case "f":
                return Group(Part(element, "num")) + "/" + Group(Part(element, "den"));
            case "rad":
            {
                var degree = Part(element, "deg");
                var radicand = Part(element, "e");
                return degree.Length > 0 ? $"√[{degree}]({radicand})" : $"√({radicand})";
            }
            case "d":
            {
                var properties = element.Element(M + "dPr");
                var begin = Character(properties, "begChr", "(");
                var end = Character(properties, "endChr", ")");
                var separator = Character(properties, "sepChr", "|");
                return begin + string.Join(separator, element.Elements(M + "e").Select(Content)) + end;
            }
            case "nary":
            {
                var symbol = Character(element.Element(M + "naryPr"), "chr", "∫");
                var lower = Part(element, "sub");
                var upper = Part(element, "sup");
                var limits = (lower.Length > 0 ? "_" + Group(lower) : "") + (upper.Length > 0 ? "^" + Group(upper) : "");
                return $"{symbol}{limits} {Part(element, "e")}";
            }
            case "func":
                return $"{Part(element, "fName")} {Part(element, "e")}";
            case "limLow":
                return Group(Part(element, "e")) + "_" + Group(Part(element, "lim"));
            case "limUpp":
                return Group(Part(element, "e")) + "^" + Group(Part(element, "lim"));
            case "eqArr":
                return string.Join("; ", element.Elements(M + "e").Select(Content));
            case "m":
                return "[" + string.Join("; ", element.Elements(M + "mr")
                    .Select(row => string.Join(", ", row.Elements(M + "e").Select(Content)))) + "]";
            case "oMath":
                return Content(element);
            default:
                // Property elements carry no text; other structures (acc, bar, box, borderBox, groupChr, phant, ...)
                // show their content.
                return element.Name.LocalName.EndsWith("Pr", StringComparison.Ordinal) ? "" : Content(element);
        }
    }

    private static string Part(XElement element, string name) =>
        element.Element(M + name) is { } part ? Content(part) : "";

    private static string Character(XElement? properties, string name, string fallback)
    {
        var character = properties?.Element(M + name);
        return character == null ? fallback : character.Attribute(M + "val")?.Value ?? "";
    }

    /// <summary>Parenthesizes an operand unless it is a single letter/number run or already a group.</summary>
    private static string Group(string operand)
    {
        if (operand.Length <= 1 || operand.All(char.IsLetterOrDigit)) return operand;
        if (operand[0] == '(' && operand[^1] == ')') return operand;
        return $"({operand})";
    }
}
