using System.Text;

namespace Atril.Pdf;

/// <summary>Simple measures of a text: language, and whether it looks like real writing.</summary>
public static class TextStats
{
    // Without accents, as Words() returns them
    static readonly Dictionary<string, HashSet<string>> Common = new()
    {
        ["es"] = [.. "de la que el en y los del se las por un para con no una su al lo como mas pero sus le ya o este si porque esta entre cuando muy sin sobre tambien me hasta hay donde".Split(' ')],
        ["en"] = [.. "the of and to in a is that for it as was with be by on not he his but at are this have from or had an they which you were all we can her has there been if".Split(' ')],
        ["pt"] = [.. "de a o que e do da em um para e com nao uma os no se na por mais as dos como mas foi ao ele das tem a seu sua ou ser quando muito ha nos ja esta".Split(' ')],
        ["fr"] = [.. "de la le et les des en un du une que est pour qui dans a par plus pas au sur ne se ce il sont la mais comme ou si leur y dont elle nous vous cette".Split(' ')],
        ["it"] = [.. "di e il la che in un a per e una sono con non del si da come le dei nel alla piu anche ma al questo o i gli della delle ha lo se".Split(' ')],
        ["de"] = [.. "der die und in den von zu das mit sich des auf fur ist im dem nicht ein eine als auch es an werden aus er hat dass sie nach wird bei einer um am sind".Split(' ')],
        ["ca"] = [.. "de la i que el en a les un per del amb no una els es al ha es com mes dels pel seu o aquest".Split(' ')],
        ["nl"] = [.. "de van een het en in is dat op te zijn met voor niet aan er om ook als dan maar bij door over ze uit".Split(' ')],
    };

    static IEnumerable<string> LatinWords(string text) => Words(text).Where(w => w.All(c => c < 0x250 && char.IsLetter(c)));

    static (string Language, double Share, int Words) Best(string text)
    {
        var words = LatinWords(text).ToList();
        if (words.Count == 0) return ("und", 0, 0);
        var best = Common.Select(l => (l.Key, Count: words.Count(l.Value.Contains))).MaxBy(l => l.Count);
        return (best.Key, (double)best.Count / words.Count, words.Count);
    }

    public static string Language(string text) => Best(text) is var b && b.Words >= 20 && b.Share > .12 ? b.Language : "und";

    /// <summary>
    /// True when a long text in Latin letters has almost none of the words every text has ("the", "de"...).
    /// It happens when the PDF's fonts say the wrong letters: on screen it reads well, but the text is nonsense.
    /// </summary>
    public static bool LooksGarbled(string text) => Best(text) is var b && b.Words >= 300 && b.Share < .06;

    /// <summary>Lower case, with accents apart; accents written as separate signs (´ + ı) are dropped.</summary>
    static string Plain(string text) =>
        string.Concat(text.Where(c => !"´¨`ˆ˜¸ˇ˚".Contains(c))).Normalize(NormalizationForm.FormKD).ToLowerInvariant().Replace('ı', 'i').Replace('ȷ', 'j');

    /// <summary>Words in lower case and without accents (PDFs write them in several ways).</summary>
    public static IEnumerable<string> Words(string text)
    {
        var w = new StringBuilder();
        foreach (var c in Plain(text))
            if (char.IsLetterOrDigit(c)) w.Append(c);
            else if (char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.NonSpacingMark) continue;
            else if (w.Length > 0) { yield return w.ToString(); w.Clear(); }
        if (w.Length > 0) yield return w.ToString();
    }

    /// <summary>How many of each letter and digit a text has.</summary>
    public static Dictionary<char, int> Letters(string text)
    {
        var d = new Dictionary<char, int>();
        foreach (var c in Plain(text))
            if (char.IsLetterOrDigit(c)) d[c] = d.GetValueOrDefault(c) + 1;
        return d;
    }

    /// <summary>How many of the expected things are also in the other group.</summary>
    public static int Shared<T>(Dictionary<T, int> expected, Dictionary<T, int> found) where T : notnull =>
        expected.Sum(e => Math.Min(e.Value, found.GetValueOrDefault(e.Key)));
}
