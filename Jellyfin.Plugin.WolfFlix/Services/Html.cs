using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.WolfFlix.Services;

/// <summary>
/// Petit arbre HTML, juste assez pour lire les pages produites par Wikipédia (balises bien fermées) :
/// mêmes opérations que le thème fait dans le navigateur avec DOMParser.
/// </summary>
public sealed partial class Noeud
{
    private static readonly HashSet<string> Vides = new(StringComparer.Ordinal) { "area", "base", "br", "col", "embed", "hr", "img", "input", "link", "meta", "source", "track", "wbr", "param" };

    public string Nom { get; private set; } = "#racine";

    /// <summary>Texte (nœud texte seulement).</summary>
    public string Texte { get; private set; } = string.Empty;

    public Dictionary<string, string> Attributs { get; } = new(StringComparer.Ordinal);

    public List<Noeud> Enfants { get; } = new();

    public Noeud? Parent { get; private set; }

    public bool EstTexte => Nom == "#texte";

    [GeneratedRegex(@"<!--.*?-->|<(/?)([a-zA-Z][a-zA-Z0-9]*)((?:\s+[^\s=/>]+(?:\s*=\s*(?:""[^""]*""|'[^']*'|[^\s>]+))?)*)\s*(/?)>", RegexOptions.Singleline)]
    private static partial Regex Balise();

    [GeneratedRegex(@"([^\s=/>]+)(?:\s*=\s*(?:""([^""]*)""|'([^']*)'|([^\s>]+)))?")]
    private static partial Regex Attribut();

    public static Noeud Lire(string html)
    {
        var racine = new Noeud();
        var pile = new List<Noeud> { racine };
        var pos = 0;
        foreach (Match m in Balise().Matches(html))
        {
            if (m.Index < pos)
            {
                continue;
            }

            if (m.Index > pos)
            {
                AjouterTexte(pile[^1], html.Substring(pos, m.Index - pos));
            }

            pos = m.Index + m.Length;
            if (m.Value.StartsWith("<!--", StringComparison.Ordinal))
            {
                continue;
            }

            var nom = m.Groups[2].Value.ToLowerInvariant();
            if (m.Groups[1].Value == "/")
            {
                for (var i = pile.Count - 1; i > 0; i--)
                {
                    if (pile[i].Nom == nom)
                    {
                        pile.RemoveRange(i, pile.Count - i);
                        break;
                    }
                }

                continue;
            }

            var n = new Noeud { Nom = nom, Parent = pile[^1] };
            foreach (Match a in Attribut().Matches(m.Groups[3].Value))
            {
                var v = a.Groups[2].Success ? a.Groups[2].Value : a.Groups[3].Success ? a.Groups[3].Value : a.Groups[4].Value;
                n.Attributs[a.Groups[1].Value.ToLowerInvariant()] = WebUtility.HtmlDecode(v);
            }

            pile[^1].Enfants.Add(n);
            if (nom is "style" or "script")
            {
                // contenu brut : sauté jusqu'à la fermeture
                var fin = html.IndexOf("</" + nom, pos, StringComparison.OrdinalIgnoreCase);
                if (fin < 0)
                {
                    return racine;
                }

                var ferme = html.IndexOf('>', fin);
                pos = ferme < 0 ? html.Length : ferme + 1;
                continue;
            }

            if (m.Groups[4].Value != "/" && !Vides.Contains(nom))
            {
                pile.Add(n);
            }
        }

        if (pos < html.Length)
        {
            AjouterTexte(pile[^1], html.Substring(pos));
        }

        return racine;
    }

    private static void AjouterTexte(Noeud parent, string brut)
    {
        if (brut.Length == 0)
        {
            return;
        }

        parent.Enfants.Add(new Noeud { Nom = "#texte", Texte = WebUtility.HtmlDecode(brut), Parent = parent });
    }

    public bool A(string classe)
        => Attributs.TryGetValue("class", out var c) && c.Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains(classe, StringComparer.Ordinal);

    public string? Attr(string nom) => Attributs.TryGetValue(nom, out var v) ? v : null;

    /// <summary>Le nœud correspond-il à l'un des sélecteurs simples (« p », « .reference », « sup.reference ») ?</summary>
    public bool Est(params string[] selecteurs)
    {
        if (EstTexte)
        {
            return false;
        }

        foreach (var s in selecteurs)
        {
            var point = s.IndexOf('.', StringComparison.Ordinal);
            var balise = point < 0 ? s : s[..point];
            var classe = point < 0 ? null : s[(point + 1)..];
            if ((balise.Length == 0 || balise == Nom) && (classe == null || A(classe)))
            {
                return true;
            }
        }

        return false;
    }

    public IEnumerable<Noeud> Descendants()
    {
        foreach (var e in Enfants)
        {
            yield return e;
            foreach (var d in e.Descendants())
            {
                yield return d;
            }
        }
    }

    public Noeud? Premier(params string[] selecteurs) => Descendants().FirstOrDefault(d => d.Est(selecteurs));

    public IEnumerable<Noeud> Elements => Enfants.Where(e => !e.EstTexte);

    /// <summary>Retire tous les descendants qui correspondent (comme querySelectorAll(...).remove()).</summary>
    public void Retirer(params string[] selecteurs)
    {
        Enfants.RemoveAll(e => e.Est(selecteurs));
        foreach (var e in Enfants)
        {
            e.Retirer(selecteurs);
        }
    }

    /// <summary>Copie (cloneNode(true)).</summary>
    public Noeud Copie()
    {
        var c = new Noeud { Nom = Nom, Texte = Texte, Parent = Parent };
        foreach (var a in Attributs)
        {
            c.Attributs[a.Key] = a.Value;
        }

        foreach (var e in Enfants)
        {
            var ce = e.Copie();
            ce.Parent = c;
            c.Enfants.Add(ce);
        }

        return c;
    }

    public string TexteComplet()
    {
        if (EstTexte)
        {
            return Texte;
        }

        var b = new StringBuilder();
        Ecrire(b);
        return b.ToString();
    }

    private void Ecrire(StringBuilder b)
    {
        foreach (var e in Enfants)
        {
            if (e.EstTexte)
            {
                b.Append(e.Texte);
            }
            else
            {
                e.Ecrire(b);
            }
        }
    }

    /// <summary>Le nœud est-il dans un élément qui correspond ?</summary>
    public bool Dans(params string[] selecteurs)
    {
        for (var p = Parent; p != null; p = p.Parent)
        {
            if (p.Est(selecteurs))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Parcours dans l'ordre du document (nœuds texte et éléments), comme TreeWalker.</summary>
    public IEnumerable<Noeud> Parcours() => Descendants();
}
