using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.WolfFlix.Services;

/// <summary>Un texte trouvé sur un site (anecdote, fait sur un acteur…), dans sa langue d'origine.</summary>
public sealed record TexteTrouve(string Texte, string Section, string Source, bool Spoil, bool Anglais, int Interet = 0);

/// <summary>Une réplique culte (IMDb) : le texte et les acteurs qui la disent.</summary>
public sealed record Replique(string Texte, List<string> Acteurs, bool Spoil, int Interet);

/// <summary>
/// Sources supplémentaires pour les fiches, lues côté serveur (le navigateur ne peut pas les lire lui-même) :
/// <list type="bullet">
/// <item>IMDb : anecdotes (« Trivia »), répliques cultes (« Quotes ») et anecdotes des acteurs qui parlent du film,
/// par l'interface qu'utilise le site d'IMDb lui-même (repli : la page « trivia »).</item>
/// <item>Articles (Screen Rant, Mental Floss, Vulture, Cracked, Première, SensCritique) trouvés par un moteur de
/// recherche gratuit, avec des filtres stricts : l'article doit porter sur CE film, sinon seul le passage dont le
/// titre nomme le film est gardé.</item>
/// <item>Voix françaises : AlloDoublage (catalogue lu une fois par mois) et Planète Jeunesse (animation).</item>
/// <item>Cinecdote : anecdotes en français (catalogue lu une fois par semaine).</item>
/// </list>
/// Une seule demande à la fois par site, avec une pause entre deux demandes, pour rester poli.
/// </summary>
public sealed partial class SourcesExternes
{
    private const string Navigateur = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0 Safari/537.36";
    private const string ImdbApi = "https://api.graphql.imdb.com/";
    private readonly IHttpClientFactory _http;
    private readonly Fiches _fiches;
    private readonly ILogger<SourcesExternes> _log;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _parSite = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DateTime> _derniere = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _index = new(1, 1);
    private Dictionary<string, List<string>>? _alloFilms;
    private Dictionary<string, List<string>>? _alloSeries;
    private Dictionary<string, List<(string Url, int? Annee)>>? _cinecdote;
    private DateTime _cinecdoteLu;
    private DateTime _alloLu;

    public SourcesExternes(IHttpClientFactory http, Fiches fiches, ILogger<SourcesExternes> log)
    {
        _http = http;
        _fiches = fiches;
        _log = log;
    }

    private static string N(string? s) => Preparation.Norm(s);

    [GeneratedRegex(@"\s+")]
    private static partial Regex Espaces();

    private static string Propre(string? t) => Espaces().Replace(WebUtility.HtmlDecode(t ?? string.Empty), " ").Trim();

    /* ---------- Web, poli : une demande à la fois par site ---------- */

    private async Task<string?> Lire(string url, CancellationToken annulation, HttpMethod? methode = null, HttpContent? corps = null, Dictionary<string, string>? entetes = null, int delaiMs = 1200)
    {
        var hote = new Uri(url).Host;
        var verrou = _parSite.GetOrAdd(hote, _ => new SemaphoreSlim(1, 1));
        await verrou.WaitAsync(annulation).ConfigureAwait(false);
        try
        {
            if (_derniere.TryGetValue(hote, out var d))
            {
                var reste = TimeSpan.FromMilliseconds(delaiMs) - (DateTime.UtcNow - d);
                if (reste > TimeSpan.Zero)
                {
                    await Task.Delay(reste, annulation).ConfigureAwait(false);
                }
            }

            using var client = _http.CreateClient();
            client.Timeout = TimeSpan.FromSeconds(20);
            using var req = new HttpRequestMessage(methode ?? HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("User-Agent", Navigateur);
            req.Headers.TryAddWithoutValidation("Accept-Language", "fr-FR,fr;q=0.9,en;q=0.7");
            if (corps == null)
            {
                req.Headers.TryAddWithoutValidation("Accept", "text/html,application/xhtml+xml,application/json;q=0.9,*/*;q=0.8");
            }

            foreach (var e in entetes ?? new Dictionary<string, string>())
            {
                req.Headers.TryAddWithoutValidation(e.Key, e.Value);
            }

            req.Content = corps;
            using var r = await client.SendAsync(req, annulation).ConfigureAwait(false);
            _derniere[hote] = DateTime.UtcNow;
            if (!r.IsSuccessStatusCode || (int)r.StatusCode == 202)
            {
                _log.LogDebug("WolfFlix : {Hote} a répondu {Code} pour {Url}", hote, (int)r.StatusCode, url);
                return null;
            }

            var octets = await r.Content.ReadAsByteArrayAsync(annulation).ConfigureAwait(false);
            if (octets.Length > 6_000_000)
            {
                return null;
            }

            return EnTexte(octets, r.Content.Headers.ContentType?.CharSet);
        }
        catch (OperationCanceledException) when (annulation.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _derniere[hote] = DateTime.UtcNow;
            _log.LogDebug(ex, "WolfFlix : lecture impossible de {Url}", url);
            return null;
        }
        finally
        {
            verrou.Release();
        }
    }

    [GeneratedRegex(@"charset\s*=\s*[""']?([\w-]+)", RegexOptions.IgnoreCase)]
    private static partial Regex Charset();

    /// <summary>Les vieux sites (AlloDoublage, Planète Jeunesse) sont parfois en ISO-8859-1 : sinon les accents casseraient.</summary>
    private static string EnTexte(byte[] octets, string? charset)
    {
        if (string.IsNullOrEmpty(charset))
        {
            var debut = Encoding.ASCII.GetString(octets, 0, Math.Min(octets.Length, 3000));
            var m = Charset().Match(debut);
            charset = m.Success ? m.Groups[1].Value : "utf-8";
        }

        charset = charset.Trim('"').ToLowerInvariant();
        var enc = charset is "iso-8859-1" or "iso-8859-15" or "latin1" or "windows-1252" or "cp1252" ? Encoding.Latin1 : Encoding.UTF8;
        return enc.GetString(octets);
    }

    private static Noeud Dom(string html)
    {
        var d = Noeud.Lire(html);
        d.Retirer("script", "style", "noscript", "svg", "template", "iframe");
        return d;
    }

    /* ==================== IMDb ==================== */

    private async Task<JsonNode?> Imdb(string requete, CancellationToken annulation)
    {
        var corps = new JsonObject { ["query"] = requete }.ToJsonString();
        var t = await Lire(ImdbApi, annulation, HttpMethod.Post, new StringContent(corps, Encoding.UTF8, "application/json"), new Dictionary<string, string>
        {
            ["Referer"] = "https://www.imdb.com/",
            ["Origin"] = "https://www.imdb.com",
            ["x-imdb-client-name"] = "imdb-web-next",
            ["x-imdb-user-country"] = "US",
            ["x-imdb-user-language"] = "en-US"
        }, 800).ConfigureAwait(false);
        if (t == null)
        {
            return null;
        }

        try
        {
            return JsonNode.Parse(t)?["data"];
        }
        catch (JsonException)
        {
            return null;
        }
    }

    [GeneratedRegex(@"^(tt|nm)\d{5,10}$")]
    private static partial Regex IdImdb();

    private static int Votes(JsonNode? n) => n?["interestScore"]?["usersInterested"]?.GetValue<int>() ?? 0;

    private static bool Spoil(JsonNode? n) => n?["isSpoiler"]?.GetValue<bool>() ?? false;

    /// <summary>Anecdotes IMDb du film, les plus appréciées d'abord.</summary>
    public async Task<List<TexteTrouve>> ImdbAnecdotes(string tt, CancellationToken annulation)
    {
        var res = new List<TexteTrouve>();
        if (!IdImdb().IsMatch(tt))
        {
            return res;
        }

        var d = await Imdb("{ title(id: \"" + tt + "\") { trivia(first: 80) { edges { node { isSpoiler interestScore { usersInterested usersVoted } text { plainText } } } } } }", annulation).ConfigureAwait(false);
        foreach (var e in (d?["title"]?["trivia"]?["edges"] as JsonArray) ?? new JsonArray())
        {
            var n = e?["node"];
            var texte = Propre(n?["text"]?["plainText"]?.GetValue<string>());
            if (texte.Length >= 40 && texte.Length <= 1200)
            {
                res.Add(new TexteTrouve(texte, "Anecdote", "IMDb (anglais), traduit", Spoil(n), true, Votes(n)));
            }
        }

        if (res.Count == 0 && d == null)
        {
            // Interface indisponible : la page « trivia » (données rangées dans la page elle-même)
            res.AddRange(await ImdbPage(tt, annulation).ConfigureAwait(false));
        }

        return res.OrderByDescending(x => x.Interet).ToList();
    }

    [GeneratedRegex(@"<script id=""__NEXT_DATA__""[^>]*>(?<j>.*?)</script>", RegexOptions.Singleline)]
    private static partial Regex NextData();

    [GeneratedRegex(@"<[^>]+>")]
    private static partial Regex Balises();

    private async Task<List<TexteTrouve>> ImdbPage(string tt, CancellationToken annulation)
    {
        var res = new List<TexteTrouve>();
        var html = await Lire("https://www.imdb.com/title/" + tt + "/trivia/", annulation).ConfigureAwait(false);
        var m = html == null ? Match.Empty : NextData().Match(html);
        if (!m.Success)
        {
            return res;
        }

        try
        {
            var racine = JsonNode.Parse(m.Groups["j"].Value)?["props"]?["pageProps"]?["contentData"];
            void Parcourir(JsonNode? n, int profondeur)
            {
                if (n == null || profondeur > 14 || res.Count >= 80)
                {
                    return;
                }

                if (n is JsonObject o)
                {
                    var html2 = (o["htmlContent"] ?? o["plaidHtml"])?.GetValue<string>();
                    if (html2 != null)
                    {
                        var texte = Propre(Balises().Replace(html2, " "));
                        if (texte.Length >= 40 && texte.Length <= 1200)
                        {
                            res.Add(new TexteTrouve(texte, "Anecdote", "IMDb (anglais), traduit", o["isSpoiler"]?.GetValue<bool>() ?? false, true));
                        }

                        return;
                    }

                    foreach (var kv in o)
                    {
                        Parcourir(kv.Value, profondeur + 1);
                    }
                }
                else if (n is JsonArray a)
                {
                    foreach (var x in a)
                    {
                        Parcourir(x, profondeur + 1);
                    }
                }
            }

            Parcourir(racine, 0);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            _log.LogDebug(ex, "WolfFlix : page IMDb illisible pour {Id}", tt);
        }

        return res;
    }

    /// <summary>Répliques cultes du film (courtes), avec les acteurs qui les disent.</summary>
    public async Task<List<Replique>> ImdbRepliques(string tt, CancellationToken annulation)
    {
        var res = new List<Replique>();
        if (!IdImdb().IsMatch(tt))
        {
            return res;
        }

        var d = await Imdb("{ title(id: \"" + tt + "\") { quotes(first: 40) { edges { node { isSpoiler interestScore { usersInterested usersVoted } lines { stageDirection text characters { character name { nameText { text } } } } } } } } }", annulation).ConfigureAwait(false);
        foreach (var e in (d?["title"]?["quotes"]?["edges"] as JsonArray) ?? new JsonArray())
        {
            var n = e?["node"];
            var lignes = (n?["lines"] as JsonArray) ?? new JsonArray();
            if (lignes.Count == 0 || lignes.Count > 4)
            {
                continue;
            }

            var b = new StringBuilder();
            var acteurs = new List<string>();
            foreach (var l in lignes)
            {
                var texte = Propre(l?["text"]?.GetValue<string>());
                var dir = Propre(l?["stageDirection"]?.GetValue<string>());
                var perso = string.Join(" et ", ((l?["characters"] as JsonArray) ?? new JsonArray())
                    .Select(c => Propre(c?["character"]?.GetValue<string>())).Where(c => c.Length > 0));
                foreach (var c in (l?["characters"] as JsonArray) ?? new JsonArray())
                {
                    var nom = Propre(c?["name"]?["nameText"]?["text"]?.GetValue<string>());
                    if (nom.Length > 0 && !acteurs.Contains(nom))
                    {
                        acteurs.Add(nom);
                    }
                }

                if (b.Length > 0)
                {
                    b.Append('\n');
                }

                b.Append(texte.Length > 0 ? (perso.Length > 0 ? perso + " : " : string.Empty) + texte : "[" + dir + "]");
            }

            var tout = b.ToString().Trim();
            if (tout.Length >= 15 && tout.Length <= 420 && acteurs.Count > 0)
            {
                res.Add(new Replique(tout, acteurs, Spoil(n), Votes(n)));
            }
        }

        return res.OrderByDescending(x => x.Interet).ToList();
    }

    /// <summary>
    /// Anecdotes des fiches IMDb des acteurs qui parlent de CE film (le titre doit y être écrit).
    /// Les identifiants IMDb des acteurs viennent de la distribution IMDb du film.
    /// </summary>
    public async Task<Dictionary<string, List<TexteTrouve>>> ImdbActeurs(string tt, IEnumerable<string> titres, CancellationToken annulation)
    {
        var res = new Dictionary<string, List<TexteTrouve>>();
        if (!IdImdb().IsMatch(tt))
        {
            return res;
        }

        var c = await Imdb("{ title(id: \"" + tt + "\") { credits(first: 14, filter: { categories: [\"actor\", \"actress\"] }) { edges { node { name { id nameText { text } } } } } } }", annulation).ConfigureAwait(false);
        var gens = ((c?["title"]?["credits"]?["edges"] as JsonArray) ?? new JsonArray())
            .Select(e => (Id: e?["node"]?["name"]?["id"]?.GetValue<string>() ?? string.Empty, Nom: Propre(e?["node"]?["name"]?["nameText"]?["text"]?.GetValue<string>())))
            .Where(x => IdImdb().IsMatch(x.Id) && x.Nom.Length > 0).DistinctBy(x => x.Id).Take(12).ToList();
        if (gens.Count == 0)
        {
            return res;
        }

        var q = new StringBuilder("{ ");
        for (var i = 0; i < gens.Count; i++)
        {
            q.Append("n").Append(i.ToString(CultureInfo.InvariantCulture)).Append(": name(id: \"").Append(gens[i].Id)
                .Append("\") { trivia(first: 100) { edges { node { isSpoiler interestScore { usersInterested usersVoted } text { plainText } } } } } ");
        }

        q.Append('}');
        var d = await Imdb(q.ToString(), annulation).ConfigureAwait(false);
        var formes = titres.Select(t => (Brut: t.Trim(), Norme: N(t))).Where(t => t.Norme.Length >= 2).DistinctBy(t => t.Norme).ToList();
        for (var i = 0; i < gens.Count; i++)
        {
            var l = new List<TexteTrouve>();
            foreach (var e in (d?["n" + i.ToString(CultureInfo.InvariantCulture)]?["trivia"]?["edges"] as JsonArray) ?? new JsonArray())
            {
                var n = e?["node"];
                var texte = Propre(n?["text"]?["plainText"]?.GetValue<string>());
                if (texte.Length < 40 || texte.Length > 900 || !ParleDe(texte, formes))
                {
                    continue;
                }

                l.Add(new TexteTrouve(texte, "Anecdote sur l'acteur", "IMDb (anglais), traduit", Spoil(n), true, Votes(n)));
            }

            if (l.Count > 0)
            {
                res[gens[i].Nom] = l.OrderByDescending(x => x.Interet).Take(3).ToList();
            }
        }

        return res;
    }

    /// <summary>
    /// Le texte nomme-t-il ce titre ? Titre de 8 lettres ou plus : comparé sans accents ni ponctuation ;
    /// titre court (« Heat », « Up ») : il doit être écrit tel quel, majuscules comprises, et entouré de séparateurs.
    /// </summary>
    private static bool ParleDe(string texte, List<(string Brut, string Norme)> titres)
    {
        var n = " " + N(texte) + " ";
        foreach (var t in titres)
        {
            if (t.Norme.Length >= 8)
            {
                if (n.Contains(" " + t.Norme + " ", StringComparison.Ordinal))
                {
                    return true;
                }
            }
            else if (t.Brut.Length >= 2)
            {
                var i = texte.IndexOf(t.Brut, StringComparison.Ordinal);
                while (i >= 0)
                {
                    var avant = i == 0 || !char.IsLetterOrDigit(texte[i - 1]);
                    var apres = i + t.Brut.Length >= texte.Length || !char.IsLetterOrDigit(texte[i + t.Brut.Length]);
                    if (avant && apres)
                    {
                        return true;
                    }

                    i = texte.IndexOf(t.Brut, i + 1, StringComparison.Ordinal);
                }
            }
        }

        return false;
    }

    /* ==================== Moteur de recherche gratuit (sans clé) ==================== */

    [GeneratedRegex(@"uddg=([^&]+)")]
    private static partial Regex Uddg();

    private async Task<List<(string Url, string Titre)>> Chercher(string requete, CancellationToken annulation)
    {
        var res = new List<(string, string)>();
        var html = await Lire("https://html.duckduckgo.com/html/", annulation, HttpMethod.Post,
            new FormUrlEncodedContent(new Dictionary<string, string> { ["q"] = requete, ["kl"] = "fr-fr" }), null, 2500).ConfigureAwait(false);
        if (html != null)
        {
            foreach (var a in Dom(html).Descendants().Where(x => x.Est("a.result__a")))
            {
                var href = a.Attr("href") ?? string.Empty;
                var m = Uddg().Match(href);
                var url = m.Success ? Uri.UnescapeDataString(m.Groups[1].Value) : href.StartsWith("http", StringComparison.Ordinal) ? href : string.Empty;
                if (url.Length > 0)
                {
                    res.Add((url, Propre(a.TexteComplet())));
                }
            }
        }

        if (res.Count == 0)
        {
            html = await Lire("https://www.bing.com/search?q=" + Uri.EscapeDataString(requete) + "&setlang=fr&count=15", annulation, null, null, null, 2500).ConfigureAwait(false);
            foreach (var li in html == null ? Enumerable.Empty<Noeud>() : Dom(html).Descendants().Where(x => x.Est("li.b_algo")))
            {
                var a = li.Descendants().FirstOrDefault(x => x.Nom == "a" && x.Dans("h2"));
                var url = a == null ? null : BingUrl(a.Attr("href"));
                if (url != null)
                {
                    res.Add((url, Propre(a!.TexteComplet())));
                }
            }
        }

        return res;
    }

    /// <summary>Bing cache parfois l'adresse dans un lien de suivi (…&amp;u=a1&lt;base64&gt;).</summary>
    private static string? BingUrl(string? href)
    {
        if (string.IsNullOrEmpty(href))
        {
            return null;
        }

        if (!href.Contains("bing.com/ck/", StringComparison.Ordinal))
        {
            return href.StartsWith("http", StringComparison.Ordinal) ? WebUtility.HtmlDecode(href) : null;
        }

        var m = Regex.Match(WebUtility.HtmlDecode(href), @"[?&]u=a1([^&]+)");
        if (!m.Success)
        {
            return null;
        }

        try
        {
            var b = m.Groups[1].Value.Replace('-', '+').Replace('_', '/');
            b = b.PadRight(b.Length + ((4 - (b.Length % 4)) % 4), '=');
            return Encoding.UTF8.GetString(Convert.FromBase64String(b));
        }
        catch (FormatException)
        {
            return null;
        }
    }

    /* ==================== Articles (filtrés) ==================== */

    private static readonly (string Hote, string Nom, bool Anglais)[] Sites =
    {
        ("screenrant.com", "Screen Rant", true),
        ("mentalfloss.com", "Mental Floss", true),
        ("vulture.com", "Vulture", true),
        ("cracked.com", "Cracked", true),
        ("premiere.fr", "Première", false),
        ("senscritique.com", "SensCritique", false)
    };

    /// <summary>Un article « anecdotes » : son titre parle de faits, secrets, coulisses…</summary>
    [GeneratedRegex(@"\b(facts?|things|trivia|behind the scenes|secrets?|you didn t know|you never knew|making of|details|stories|anecdotes?|coulisses|tournage|le saviez vous|ce que vous ne saviez|choses|infos?|revelations?|easter eggs?)\b")]
    private static partial Regex ArticleAnecdotes();

    /// <summary>Intertitres de pub, de liens et de navigation : jamais des anecdotes.</summary>
    [GeneratedRegex(@"\b(related|read more|more from|next|newsletter|subscribe|sign up|advertisement|watch now|where to watch|stream|a lire aussi|lire aussi|voir aussi|publicite|abonnez|bande annonce|trailer|comments?|commentaires|partager|share|follow us|suivez)\b")]
    private static partial Regex IntertitreBruit();

    [GeneratedRegex(@"\b(19|20)\d\d\b")]
    private static partial Regex Annee();

    /// <summary>
    /// Anecdotes d'articles de presse cinéma sur CE film. Filtres : (1) le titre du résultat de recherche nomme le
    /// film ; (2) le titre de l'article aussi ; (3) une autre année que celle du film dans le titre = un autre film
    /// (remake) : écarté ; (4) article consacré au film et de type « anecdotes » : chaque passage est gardé ;
    /// article sur plusieurs films : seul le passage dont l'intertitre nomme le film est gardé.
    /// </summary>
    public async Task<List<TexteTrouve>> Articles(IReadOnlyList<string> titres, string? titreFr, int? annee, bool serie, CancellationToken annulation)
    {
        var res = new List<TexteTrouve>();
        var formes = titres.Concat(titreFr == null ? Array.Empty<string>() : new[] { titreFr })
            .Select(t => (Brut: t.Trim(), Norme: N(t))).Where(t => t.Norme.Length >= 3).DistinctBy(t => t.Norme).ToList();
        var original = titres.FirstOrDefault(t => N(t).Length >= 3);
        if (original == null)
        {
            return res;
        }

        var an = annee?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;
        var requetes = new List<(string Q, bool Anglais)>
        {
            ("\"" + original + "\" " + an + (serie ? " series" : " movie") + " behind the scenes facts site:screenrant.com OR site:mentalfloss.com OR site:vulture.com OR site:cracked.com", true),
            ("\"" + (titreFr ?? original) + "\" " + an + " anecdotes tournage site:premiere.fr OR site:senscritique.com", false)
        };
        var vus = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (q, anglais) in requetes)
        {
            var trouves = await Chercher(q, annulation).ConfigureAwait(false);
            var pris = 0;
            foreach (var (url, titre) in trouves)
            {
                if (pris >= 2 || res.Count >= 30)
                {
                    break;
                }

                Uri u;
                try
                {
                    u = new Uri(url);
                }
                catch (UriFormatException)
                {
                    continue;
                }

                var site = Sites.FirstOrDefault(s => u.Host == s.Hote || u.Host.EndsWith("." + s.Hote, StringComparison.OrdinalIgnoreCase));
                if (site.Hote == null || site.Anglais != anglais || !vus.Add(u.GetLeftPart(UriPartial.Path)))
                {
                    continue;
                }

                // Filtre 1 : le résultat nomme le film
                if (!ParleDe(titre, formes))
                {
                    continue;
                }

                var l = await LireArticle(u.ToString(), formes, an, site.Nom, site.Anglais, annulation).ConfigureAwait(false);
                if (l.Count > 0)
                {
                    pris++;
                    res.AddRange(l);
                }
            }
        }

        return res;
    }

    private async Task<List<TexteTrouve>> LireArticle(string url, List<(string Brut, string Norme)> formes, string annee, string nomSite, bool anglais, CancellationToken annulation)
    {
        var res = new List<TexteTrouve>();
        var html = await Lire(url, annulation).ConfigureAwait(false);
        if (html == null)
        {
            return res;
        }

        var dom = Dom(html);
        var h1 = Propre(dom.Premier("h1")?.TexteComplet() ?? dom.Premier("title")?.TexteComplet());
        dom.Retirer("header", "footer", "nav", "aside", "form", "figure", "figcaption", "button");
        // Filtre 2 : l'article nomme le film dans son titre ; filtre 3 : pas l'année d'un autre film
        var consacre = ParleDe(h1, formes);
        var anneesTitre = Annee().Matches(h1).Select(m => m.Value).ToList();
        if (consacre && annee.Length == 4 && anneesTitre.Count > 0 && !anneesTitre.Any(a => Math.Abs(int.Parse(a, CultureInfo.InvariantCulture) - int.Parse(annee, CultureInfo.InvariantCulture)) <= 1))
        {
            return res;
        }

        var dedie = consacre && ArticleAnecdotes().IsMatch(N(h1));
        // Le corps : le bloc qui contient le plus de paragraphes
        var corps = dom.Descendants().Where(x => x.Est("article", "div", "section", "main"))
            .Select(x => (N: x, P: x.Elements.Count(e => e.Nom == "p")))
            .OrderByDescending(x => x.P).FirstOrDefault().N ?? dom;
        string? intertitre = null;
        var morceaux = new List<string>();
        void Fermer()
        {
            if (intertitre == null || morceaux.Count == 0)
            {
                morceaux.Clear();
                return;
            }

            var texte = Propre(string.Join(" ", morceaux));
            morceaux.Clear();
            var garder = !IntertitreBruit().IsMatch(N(intertitre)) && (dedie || ParleDe(intertitre, formes));
            if (garder && texte.Length >= 60 && texte.Length <= 1400 && !IntertitreBruit().IsMatch(N(texte.Length > 120 ? texte[..120] : texte)))
            {
                res.Add(new TexteTrouve(texte, Propre(Regex.Replace(intertitre, @"^\s*\d+[\.\)]?\s*", string.Empty)), nomSite + (anglais ? " (anglais), traduit" : string.Empty), false, anglais));
            }
        }

        foreach (var e in corps.Descendants().Where(x => x.Est("h2", "h3", "p", "li")))
        {
            if (e.Nom is "h2" or "h3")
            {
                Fermer();
                intertitre = Propre(e.TexteComplet());
            }
            else if (intertitre != null && !e.Dans("li") && !(e.Nom == "p" && e.Dans("li")) && morceaux.Count < 6)
            {
                var t = Propre(e.TexteComplet());
                if (t.Length > 0)
                {
                    morceaux.Add(t);
                }
            }

            if (res.Count >= 15)
            {
                break;
            }
        }

        Fermer();
        // Un article consacré au film mais qui n'en dit presque rien : écarté (souvent une page de liens)
        return res.Count >= (dedie ? 2 : 1) ? res : new List<TexteTrouve>();
    }

    /* ==================== Cinecdote ==================== */

    [GeneratedRegex(@"/(film|serie)/(\d+)/([a-z0-9-]+)")]
    private static partial Regex LienCinecdote();

    private async Task ChargerCinecdote(CancellationToken annulation)
    {
        if (_cinecdote != null && DateTime.UtcNow - _cinecdoteLu < TimeSpan.FromDays(7))
        {
            return;
        }

        var memo = _fiches.LireMemo("ext|cinecdote", TimeSpan.FromDays(7));
        var idx = new Dictionary<string, List<(string Url, int? Annee)>>(StringComparer.Ordinal);
        if (memo != null)
        {
            try
            {
                foreach (var kv in JsonNode.Parse(memo)!.AsObject())
                {
                    idx[kv.Key] = ((kv.Value as JsonArray) ?? new JsonArray()).Select(x => (x?["u"]?.GetValue<string>() ?? string.Empty, x?["a"] is JsonValue va && va.TryGetValue<int>(out var ya) ? ya : (int?)null)).ToList();
                }
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException)
            {
                idx.Clear();
            }
        }

        if (idx.Count == 0)
        {
            foreach (var genre in new[] { "films", "series" })
            {
                var avant = -1;
                for (var page = 1; page <= 150; page++)
                {
                    var html = await Lire("https://cinecdote.fr/" + genre + "?page=" + page.ToString(CultureInfo.InvariantCulture), annulation).ConfigureAwait(false);
                    if (html == null)
                    {
                        break;
                    }

                    var dom = Dom(html);
                    foreach (var a in dom.Descendants().Where(x => x.Nom == "a"))
                    {
                        var m = LienCinecdote().Match(a.Attr("href") ?? string.Empty);
                        if (!m.Success || (m.Groups[1].Value == "film") != (genre == "films"))
                        {
                            continue;
                        }

                        var url = "https://cinecdote.fr/" + m.Groups[1].Value + "/" + m.Groups[2].Value + "/" + m.Groups[3].Value;
                        var texte = Propre((a.Parent ?? a).TexteComplet());
                        var ma = Annee().Matches(texte);
                        int? an = ma.Count > 0 ? int.Parse(ma[^1].Value, CultureInfo.InvariantCulture) : null;
                        foreach (var cle in new[] { N(m.Groups[3].Value.Replace('-', ' ')), N(Propre(a.TexteComplet())) }.Where(c => c.Length >= 2).Distinct())
                        {
                            if (!idx.TryGetValue(cle, out var l))
                            {
                                idx[cle] = l = new List<(string, int?)>();
                            }

                            if (!l.Any(x => x.Url == url))
                            {
                                l.Add((url, an));
                            }
                        }
                    }

                    var total = idx.Values.Sum(v => v.Count);
                    if (total == avant)
                    {
                        break;   // page vide ou déjà vue : fin du catalogue
                    }

                    avant = total;
                }
            }

            if (idx.Count > 0)
            {
                var o = new JsonObject();
                foreach (var kv in idx)
                {
                    o[kv.Key] = new JsonArray(kv.Value.Select(x => (JsonNode)new JsonObject { ["u"] = x.Url, ["a"] = x.Annee }).ToArray());
                }

                _fiches.EcrireMemo("ext|cinecdote", o.ToJsonString(), 4_000_000);
            }
        }

        _cinecdote = idx;
        _cinecdoteLu = DateTime.UtcNow;
    }

    /// <summary>Anecdotes de Cinecdote (en français) pour ce film ou cette série.</summary>
    public async Task<List<TexteTrouve>> Cinecdote(IEnumerable<string> titres, int? annee, bool serie, CancellationToken annulation)
    {
        var res = new List<TexteTrouve>();
        await _index.WaitAsync(annulation).ConfigureAwait(false);
        try
        {
            await ChargerCinecdote(annulation).ConfigureAwait(false);
        }
        finally
        {
            _index.Release();
        }

        var genre = serie ? "/serie/" : "/film/";
        string? url = null;
        foreach (var t in titres.Select(N).Where(t => t.Length >= 2).Distinct())
        {
            if (_cinecdote == null || !_cinecdote.TryGetValue(t, out var l))
            {
                continue;
            }

            var bons = l.Where(x => x.Url.Contains(genre, StringComparison.Ordinal) && (annee == null || x.Annee == null || Math.Abs(x.Annee.Value - annee.Value) <= 1)).ToList();
            if (bons.Count == 1 || (bons.Count > 1 && annee != null && bons.Count(x => x.Annee != null) == 1))
            {
                url = bons.Count == 1 ? bons[0].Url : bons.First(x => x.Annee != null).Url;
                break;
            }
        }

        if (url == null)
        {
            return res;
        }

        var html = await Lire(url, annulation).ConfigureAwait(false);
        if (html == null)
        {
            return res;
        }

        var dom = Dom(html);
        dom.Retirer("header", "footer", "nav", "aside", "form", "button");
        string? titre = null;
        var morceaux = new List<string>();
        void Fermer()
        {
            var texte = Propre(string.Join(" ", morceaux)).Replace("Anecdote copiée !", string.Empty, StringComparison.Ordinal).Trim();
            if (titre != null && texte.Length >= 40 && texte.Length <= 1500)
            {
                res.Add(new TexteTrouve(texte, titre, "Cinecdote", false, false));
            }

            morceaux.Clear();
        }

        foreach (var e in dom.Descendants().Where(x => x.Est("h3", "p")))
        {
            if (e.Nom == "h3")
            {
                Fermer();
                titre = Propre(e.TexteComplet().Replace("Cinecdote", string.Empty, StringComparison.Ordinal));
                if (titre.Length < 2 || titre.Length > 120)
                {
                    titre = null;
                }
            }
            else if (titre != null)
            {
                morceaux.Add(e.TexteComplet());
            }
        }

        Fermer();
        return res.Take(40).ToList();
    }

    /* ==================== AlloDoublage ==================== */

    [GeneratedRegex(@"definition\.php\?val=(\d+)_[^""'&#\s]*")]
    private static partial Regex LienAllo();

    [GeneratedRegex(@"val2=\d+_(\d+)_\d+_")]
    private static partial Regex PageAllo();

    private async Task<Dictionary<string, List<string>>> CatalogueAllo(string dossier, string categorie, CancellationToken annulation)
    {
        var idx = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var vus = new HashSet<string>(StringComparer.Ordinal);
        var num = categorie.Split('_', 2)[0];
        var nom = categorie.Split('_', 2)[1];
        var debut = 0;
        for (var tour = 0; tour < 900; tour++)
        {
            var html = await Lire("https://www.allodoublage.com/" + dossier + "/cat.php?val2=" + num + "_" + debut.ToString(CultureInfo.InvariantCulture) + "_100_" + nom, annulation, null, null, null, 1000).ConfigureAwait(false);
            if (html == null)
            {
                break;
            }

            var suivant = int.MaxValue;
            foreach (var a in Dom(html).Descendants().Where(x => x.Nom == "a"))
            {
                var href = WebUtility.HtmlDecode(a.Attr("href") ?? string.Empty);
                var p = PageAllo().Match(href);
                if (p.Success && href.Contains("cat.php", StringComparison.Ordinal))
                {
                    var x = int.Parse(p.Groups[1].Value, CultureInfo.InvariantCulture);
                    if (x > debut && x < suivant)
                    {
                        suivant = x;   // « Page suivante » : le plus petit décalage après celui-ci
                    }

                    continue;
                }

                var m = LienAllo().Match(href);
                var texte = Propre(a.TexteComplet());
                var bonDossier = href.Contains(dossier + "/definition", StringComparison.Ordinal) || href.StartsWith("definition", StringComparison.Ordinal);
                if (!m.Success || !bonDossier || texte.Length < 2)
                {
                    continue;
                }

                var url = "https://www.allodoublage.com/" + dossier + "/" + m.Value;
                if (!vus.Add(url))
                {
                    continue;
                }

                var cle = N(texte);
                if (!idx.TryGetValue(cle, out var l))
                {
                    idx[cle] = l = new List<string>();
                }

                l.Add(url);
            }

            if (suivant == int.MaxValue)
            {
                break;   // dernière page
            }

            debut = suivant;
        }

        return idx;
    }

    /// <summary>Lit le catalogue AlloDoublage (films et séries) une fois par mois. À lancer par la tâche planifiée.</summary>
    public async Task PreparerCatalogues(CancellationToken annulation)
    {
        await _index.WaitAsync(annulation).ConfigureAwait(false);
        try
        {
            await ChargerCinecdote(annulation).ConfigureAwait(false);
            if (_alloFilms != null && DateTime.UtcNow - _alloLu < TimeSpan.FromDays(30))
            {
                return;
            }

            var memo = _fiches.LireMemo("ext|allodoublage", TimeSpan.FromDays(30));
            if (memo != null)
            {
                try
                {
                    var o = JsonNode.Parse(memo)!;
                    _alloFilms = Depuis(o["films"]);
                    _alloSeries = Depuis(o["series"]);
                    _alloLu = DateTime.UtcNow;
                    return;
                }
                catch (Exception ex) when (ex is JsonException or InvalidOperationException or NullReferenceException)
                {
                    _log.LogDebug(ex, "WolfFlix : catalogue AlloDoublage gardé illisible");
                }
            }

            var films = await CatalogueAllo("glossaire", "1_films+cinemas", annulation).ConfigureAwait(false);
            var series = await CatalogueAllo("fiches-series", "94_series-tv", annulation).ConfigureAwait(false);
            if (films.Count > 0)
            {
                _fiches.EcrireMemo("ext|allodoublage", new JsonObject { ["films"] = Vers(films), ["series"] = Vers(series) }.ToJsonString(), 6_000_000);
                _alloFilms = films;
                _alloSeries = series;
                _alloLu = DateTime.UtcNow;
            }
        }
        finally
        {
            _index.Release();
        }

        static Dictionary<string, List<string>> Depuis(JsonNode? n)
        {
            var d = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            foreach (var kv in (n as JsonObject) ?? new JsonObject())
            {
                d[kv.Key] = ((kv.Value as JsonArray) ?? new JsonArray()).Select(x => x?.GetValue<string>() ?? string.Empty).Where(x => x.Length > 0).ToList();
            }

            return d;
        }

        static JsonObject Vers(Dictionary<string, List<string>> d)
        {
            var o = new JsonObject();
            foreach (var kv in d)
            {
                o[kv.Key] = new JsonArray(kv.Value.Select(x => (JsonNode)JsonValue.Create(x)!).ToArray());
            }

            return o;
        }
    }

    /// <summary>
    /// Voix françaises d'AlloDoublage : acteur (VO) → comédien (VF), lus sur la fiche du film. Le catalogue doit
    /// avoir été lu (tâche planifiée) ; sinon rien. Plusieurs fiches au même titre : celle qui porte l'année.
    /// </summary>
    public async Task<Dictionary<string, string>> AlloDoublage(IEnumerable<string> titres, int? annee, bool serie, CancellationToken annulation)
    {
        var res = new Dictionary<string, string>(StringComparer.Ordinal);
        var idx = serie ? _alloSeries : _alloFilms;
        if (idx == null)
        {
            return res;
        }

        var candidats = titres.Select(N).Where(t => t.Length >= 2).Distinct().SelectMany(t => idx.TryGetValue(t, out var l) ? l : new List<string>()).Distinct().Take(4).ToList();
        foreach (var url in candidats)
        {
            var html = await Lire(url, annulation, null, null, null, 1000).ConfigureAwait(false);
            if (html == null)
            {
                continue;
            }

            var dom = Dom(html);
            var texte = dom.TexteComplet();
            if (annee != null && (candidats.Count > 1 || Annee().IsMatch(texte)) && !Enumerable.Range(annee.Value - 1, 3).Any(a => texte.Contains(a.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)))
            {
                continue;   // une autre version (remake, autre saison…)
            }

            var liens = dom.Descendants().Where(x => x.Nom == "a" && ((x.Attr("href") ?? string.Empty).Contains("acteurs_vo/", StringComparison.Ordinal) || (x.Attr("href") ?? string.Empty).Contains("comediens_vf/", StringComparison.Ordinal))).ToList();
            for (var i = 0; i < liens.Count; i++)
            {
                if (!(liens[i].Attr("href") ?? string.Empty).Contains("acteurs_vo/", StringComparison.Ordinal))
                {
                    continue;
                }

                var vo = Propre(liens[i].TexteComplet());
                Noeud? vf = null;
                // Rangée de tableau : le comédien est dans la même rangée
                var rangee = liens[i].Parent;
                while (rangee != null && rangee.Nom != "tr")
                {
                    rangee = rangee.Parent;
                }

                if (rangee != null)
                {
                    vf = rangee.Descendants().FirstOrDefault(x => x.Nom == "a" && (x.Attr("href") ?? string.Empty).Contains("comediens_vf/", StringComparison.Ordinal));
                }
                else if (i + 1 < liens.Count && (liens[i + 1].Attr("href") ?? string.Empty).Contains("comediens_vf/", StringComparison.Ordinal))
                {
                    vf = liens[i + 1];
                }

                var nomVf = vf == null ? string.Empty : Propre(vf.TexteComplet());
                if (vo.Length > 1 && nomVf.Length > 1 && !res.ContainsKey(N(vo)))
                {
                    res[N(vo)] = nomVf;
                }
            }

            if (res.Count > 0)
            {
                break;
            }
        }

        return res;
    }

    /* ==================== Planète Jeunesse (animation) ==================== */

    [GeneratedRegex(@"fiche-(\d+)-([a-z0-9-]+?)(-castetendu)?\.html")]
    private static partial Regex LienPj();

    [GeneratedRegex(@"\b(voix quebecoises|voix originales|voix japonaises|voix anglaises|voix additionnelles|generique|musique|chansons?|production|realisation|episodes?)\b")]
    private static partial Regex FinVoixPj();

    /// <summary>Voix françaises d'un dessin animé : personnage → comédien.</summary>
    public async Task<Dictionary<string, string>> PlaneteJeunesse(IEnumerable<string> titres, int? annee, CancellationToken annulation)
    {
        var res = new Dictionary<string, string>(StringComparer.Ordinal);
        string? fiche = null;
        foreach (var t in titres.Where(t => N(t).Length >= 3).Distinct().Take(2))
        {
            var html = await Lire("https://www.planete-jeunesse.com/recherche.php?MOT=" + Uri.EscapeDataString(t).Replace("%20", "+", StringComparison.Ordinal), annulation).ConfigureAwait(false);
            if (html == null)
            {
                continue;
            }

            foreach (var a in Dom(html).Descendants().Where(x => x.Nom == "a"))
            {
                var m = LienPj().Match(a.Attr("href") ?? string.Empty);
                if (!m.Success || m.Groups[3].Success)
                {
                    continue;
                }

                var texte = Propre((a.Parent ?? a).TexteComplet());
                var titreLien = Propre(a.TexteComplet());
                // Le titre du lien est exactement celui du film (sans « Film 1 : … ») et l'année correspond
                var nl = N(titreLien);
                var bonTitre = nl == N(t) || (nl.StartsWith(N(t) + " ", StringComparison.Ordinal) && nl[N(t).Length..].Trim().All(c => char.IsDigit(c) || c == ' '));
                var bonneAnnee = annee == null || Annee().Matches(texte).Any(x => Math.Abs(int.Parse(x.Value, CultureInfo.InvariantCulture) - annee.Value) <= 1);
                if (bonTitre && bonneAnnee)
                {
                    fiche = "https://www.planete-jeunesse.com/fiche-" + m.Groups[1].Value + "-" + m.Groups[2].Value;
                    break;
                }
            }

            if (fiche != null)
            {
                break;
            }
        }

        if (fiche == null)
        {
            return res;
        }

        var page = await Lire(fiche + "-castetendu.html", annulation).ConfigureAwait(false) ?? await Lire(fiche + ".html", annulation).ConfigureAwait(false);
        if (page == null)
        {
            return res;
        }

        var dans = false;
        string? comedien = null;
        foreach (var n in Dom(page).Descendants())
        {
            if (n.EstTexte)
            {
                var t = Propre(n.Texte);
                if (t.Length == 0)
                {
                    continue;
                }

                var nt = N(t);
                if (nt.Contains("voix francaises", StringComparison.Ordinal))
                {
                    dans = true;
                    comedien = null;
                    continue;
                }

                if (dans && FinVoixPj().IsMatch(nt) && t.Length < 60 && n.Parent?.Nom != "a")
                {
                    if (res.Count > 0)
                    {
                        break;
                    }

                    dans = false;
                    continue;
                }

                if (dans && comedien != null && n.Parent?.Nom != "a" && !n.Dans("a") && t.Length <= 70)
                {
                    // Le personnage suit le nom du comédien (« Tilt »), parfois avec une note entre parenthèses
                    var perso = Regex.Replace(t, @"\s*\(.*$", string.Empty).Trim(' ', ':', '-', '–', ',');
                    foreach (var p in perso.Split(new[] { " / ", ", ", " et " }, StringSplitOptions.RemoveEmptyEntries))
                    {
                        var np = N(p);
                        if (np.Length >= 2 && !res.ContainsKey(np))
                        {
                            res[np] = comedien;
                        }
                    }

                    comedien = null;
                }
            }
            else if (dans && n.Nom == "a" && (n.Attr("href") ?? string.Empty).Contains("staff-", StringComparison.Ordinal))
            {
                comedien = Propre(n.TexteComplet());
                if (comedien.Length < 2)
                {
                    comedien = null;
                }
            }
        }

        return res;
    }
}
