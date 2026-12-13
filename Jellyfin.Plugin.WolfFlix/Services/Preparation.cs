using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.WolfFlix.Services;

/// <summary>
/// Préparation des fiches À L'AVANCE, sur le serveur (tâche planifiée « Préparer les fiches » + chaque nouveau film
/// ou nouvelle série, 15 minutes après son ajout). Fait exactement ce que le thème fait quand on ouvre une fiche
/// (TMDB, Wikidata, Wikipédia français et anglais, AlloCiné, voix françaises, photos, rôles traduits, fiches des
/// acteurs) et le range dans le mémo du thème : à l'ouverture, tout est déjà là.
/// Les clés du mémo sont celles du thème : f6:, vf4:, vf5:, ph1:, ro1: (œuvre, identifiant Jellyfin),
/// pa1: (personne, identifiant TMDB), wp3: (article Wikipédia d'une personne).
/// </summary>
public sealed partial class Preparation : IHostedService, IDisposable
{
    private const string Agent = "WolfFlix-Jellyfin/0.18 (extension Jellyfin personnelle; https://github.com/FenrirRavenswood)";
    private static readonly TimeSpan Frais = TimeSpan.FromDays(20);
    private readonly ILibraryManager _bibliotheque;
    private readonly IHttpClientFactory _http;
    private readonly Fiches _fiches;
    private readonly Allocine _allocine;
    private readonly Traduction _traduction;
    private readonly WikiDoublage _wikiDoublage;
    private readonly SourcesExternes _sources;
    private readonly ILogger<Preparation> _log;
    private readonly ConcurrentDictionary<Guid, Task<JsonNode?>> _extrasEnCours = new();
    private readonly SemaphoreSlim _wiki = new(4, 4);
    private readonly SemaphoreSlim _un = new(1, 1);
    private readonly ConcurrentDictionary<Guid, DateTime> _nouveaux = new();
    private Timer? _minuterie;

    public Preparation(ILibraryManager bibliotheque, IHttpClientFactory http, Fiches fiches, Allocine allocine, Traduction traduction, WikiDoublage wikiDoublage, SourcesExternes sources, ILogger<Preparation> log)
    {
        _sources = sources;
        _bibliotheque = bibliotheque;
        _http = http;
        _fiches = fiches;
        _allocine = allocine;
        _traduction = traduction;
        _wikiDoublage = wikiDoublage;
        _log = log;
    }

    /// <summary>Œuvres préparées lors du dernier passage.</summary>
    public int Preparees { get; private set; }

    /* ---------- Nouveaux titres : préparés 15 minutes après leur ajout ---------- */

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _bibliotheque.ItemAdded += Ajoute;
        _minuterie = new Timer(_ => _ = Nouveaux(), null, TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(5));
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _bibliotheque.ItemAdded -= Ajoute;
        _minuterie?.Change(Timeout.Infinite, Timeout.Infinite);
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        _minuterie?.Dispose();
        _wiki.Dispose();
        _un.Dispose();
    }

    private void Ajoute(object? sender, ItemChangeEventArgs e)
    {
        if (e.Item is Movie or Series)
        {
            _nouveaux[e.Item.Id] = DateTime.UtcNow;
        }
    }

    private async Task Nouveaux()
    {
        var prets = _nouveaux.Where(x => DateTime.UtcNow - x.Value > TimeSpan.FromMinutes(15)).Select(x => x.Key).ToList();
        if (prets.Count == 0 || !await _un.WaitAsync(0).ConfigureAwait(false))
        {
            return;
        }

        try
        {
            var personnes = new HashSet<string>();
            foreach (var id in prets)
            {
                _nouveaux.TryRemove(id, out _);
                if (_bibliotheque.GetItemById(id) is { } item and (Movie or Series))
                {
                    await Oeuvre(item, personnes, true, CancellationToken.None).ConfigureAwait(false);
                }
            }

            foreach (var p in personnes)
            {
                await Personne(p, false, CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            _log.LogDebug(ex, "WolfFlix : préparation des nouveaux titres interrompue");
        }
        finally
        {
            _un.Release();
        }
    }

    /* ---------- Tâche planifiée : toute la médiathèque ---------- */

    public async Task ToutPreparer(IProgress<double> progres, CancellationToken annulation)
    {
        await _un.WaitAsync(annulation).ConfigureAwait(false);
        try
        {
            var items = _bibliotheque.GetItemList(new InternalItemsQuery { IncludeItemTypes = new[] { BaseItemKind.Movie, BaseItemKind.Series }, Recursive = true, IsVirtualItem = false })
                .OrderByDescending(i => i.DateCreated).ToList();
            var personnes = new HashSet<string>();
            Preparees = 0;
            try
            {
                // Catalogues AlloDoublage (une fois par mois) et Cinecdote (une fois par semaine)
                await _sources.PreparerCatalogues(annulation).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _log.LogDebug(ex, "WolfFlix : catalogues de doublage non lus");
            }

            for (var i = 0; i < items.Count; i++)
            {
                annulation.ThrowIfCancellationRequested();
                try
                {
                    if (await Oeuvre(items[i], personnes, false, annulation).ConfigureAwait(false))
                    {
                        Preparees++;
                    }
                }
                catch (OperationCanceledException) when (annulation.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _log.LogDebug(ex, "WolfFlix : fiche de {Titre} non préparée", items[i].Name);
                }

                progres.Report(70.0 * (i + 1) / Math.Max(1, items.Count));
            }

            var liste = personnes.ToList();
            var faites = 0;
            await Parallel.ForEachAsync(liste, new ParallelOptions { MaxDegreeOfParallelism = 2, CancellationToken = annulation }, async (p, jeton) =>
            {
                try
                {
                    await Personne(p, false, jeton).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (jeton.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _log.LogDebug(ex, "WolfFlix : fiche de la personne {Id} non préparée", p);
                }

                progres.Report(70 + (30.0 * Interlocked.Increment(ref faites) / Math.Max(1, liste.Count)));
            }).ConfigureAwait(false);
            _log.LogInformation("WolfFlix : {N} fiches d'œuvres et {P} fiches de personnes vérifiées", items.Count, liste.Count);
        }
        finally
        {
            _un.Release();
        }
    }

    /* ---------- Mémo du thème ---------- */

    private bool Pret(string cle) => _fiches.LireMemo("theme|" + cle, Frais) != null;

    private void Garder(string cle, JsonNode? d)
    {
        var o = new JsonObject { ["t"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), ["d"] = d };
        _fiches.EcrireMemo("theme|" + cle, o.ToJsonString());
    }

    /* ---------- Web ---------- */

    private async Task<JsonNode?> Json(string url, CancellationToken annulation, bool wiki = true)
    {
        if (wiki)
        {
            await _wiki.WaitAsync(annulation).ConfigureAwait(false);
        }

        try
        {
            using var client = _http.CreateClient();
            client.Timeout = TimeSpan.FromSeconds(30);
            for (var essai = 0; ; essai++)
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.TryAddWithoutValidation("User-Agent", Agent);
                req.Headers.TryAddWithoutValidation("Accept", "application/json");
                using var r = await client.SendAsync(req, annulation).ConfigureAwait(false);
                var code = (int)r.StatusCode;
                if ((code == 429 || code >= 500) && essai < 3)
                {
                    // Trop de demandes ou service occupé : on attend puis on réessaie (sinon la fiche serait gardée incomplète)
                    var attente = r.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(5 * (essai + 1) * (essai + 1));
                    await Task.Delay(attente > TimeSpan.FromSeconds(60) ? TimeSpan.FromSeconds(60) : attente, annulation).ConfigureAwait(false);
                    continue;
                }

                if (!r.IsSuccessStatusCode)
                {
                    return null;
                }

                var t = await r.Content.ReadAsStringAsync(annulation).ConfigureAwait(false);
                return JsonNode.Parse(t);
            }
        }
        catch (OperationCanceledException) when (annulation.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _log.LogDebug(ex, "WolfFlix : lecture impossible de {Url}", url);
            return null;
        }
        finally
        {
            if (wiki)
            {
                _wiki.Release();
            }
        }
    }

    private Task<JsonNode?> WikiApi(string langue, string requete, CancellationToken annulation)
        => Json("https://" + langue + ".wikipedia.org/w/api.php?format=json&" + requete, annulation);

    private static string P(string s) => Uri.EscapeDataString(s);

    private Task<JsonNode?> Wikidata(IEnumerable<string> ids, string props, CancellationToken annulation)
        => Json("https://www.wikidata.org/w/api.php?action=wbgetentities&format=json&languages=fr|en&sitefilter=frwiki|enwiki&props=" + P(props) + "&ids=" + P(string.Join('|', ids)), annulation);

    private Task<JsonNode?> Sparql(string q, CancellationToken annulation)
        => Json("https://query.wikidata.org/sparql?format=json&query=" + P(q), annulation);

    private static IEnumerable<JsonNode> Liaisons(JsonNode? r)
        => (r?["results"]?["bindings"] as JsonArray)?.Where(b => b != null).Select(b => b!) ?? Enumerable.Empty<JsonNode>();

    private static string? S(JsonNode? n)
    {
        try
        {
            return n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>Clé du relais TMDB (la même que WolfFlix/Tmdb, pour que le thème trouve la réponse déjà prête).</summary>
    public static string CleTmdb(string chemin, string? langue, string? langues, string? source, string? ajouts, string? languesImages, string? requete, int? annee)
        => "tmdb|" + chemin + "|" + langue + "|" + langues + "|" + source + "|" + ajouts + "|" + languesImages + "|" + requete + "|" + annee;

    private async Task<JsonNode?> Tmdb(string chemin, string? langue, string? source, string? ajouts, string? languesImages, CancellationToken annulation)
    {
        var cle = Plugin.Instance?.Configuration.TmdbCle;
        if (string.IsNullOrWhiteSpace(cle))
        {
            return null;
        }

        var cache = "web|" + CleTmdb(chemin, langue, null, source, ajouts, languesImages, null, null);
        var deja = _fiches.LireMemo(cache, TimeSpan.FromDays(6));
        if (deja != null)
        {
            try
            {
                return JsonNode.Parse(deja);
            }
            catch (JsonException)
            {
                // refait plus bas
            }
        }

        var q = "api_key=" + P(cle.Trim());
        if (langue != null)
        {
            q += "&language=" + P(langue);
        }

        if (source != null)
        {
            q += "&external_source=" + source;
        }

        if (ajouts != null)
        {
            q += "&append_to_response=" + ajouts;
        }

        if (languesImages != null)
        {
            q += "&include_image_language=" + languesImages;
        }

        var r = await Json("https://api.themoviedb.org/3/" + chemin + "?" + q, annulation, false).ConfigureAwait(false);
        if (r != null)
        {
            _fiches.EcrireMemo(cache, r.ToJsonString(), 4_000_000);
        }

        return r;
    }

    private async Task<List<string?>> Traduire(List<string> textes, CancellationToken annulation)
    {
        var res = new List<string?>();
        for (var i = 0; i < textes.Count; i += 50)
        {
            var lot = textes.Skip(i).Take(50).ToList();
            string[] tr;
            try
            {
                tr = await _traduction.Traduire(lot, annulation).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (annulation.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                tr = lot.ToArray();
            }

            for (var j = 0; j < lot.Count; j++)
            {
                var x = j < tr.Length ? tr[j] : null;
                res.Add(!string.IsNullOrWhiteSpace(x) && x != lot[j] ? x : null);
            }
        }

        return res;
    }

    /* ---------- Textes ---------- */

    [GeneratedRegex(@"[^\p{L}\p{N}\p{M}]+")]
    private static partial Regex NonLettres();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Espaces();

    /// <summary>Comme norm() du thème : sans accents latins ni ponctuation, toutes écritures gardées.</summary>
    public static string Norm(string? s)
    {
        var d = (s ?? string.Empty).Normalize(NormalizationForm.FormD);
        var b = new StringBuilder(d.Length);
        foreach (var c in d)
        {
            if (c < '\u0300' || c > '\u036f')
            {
                b.Append(c);
            }
        }

        return NonLettres().Replace(b.ToString().ToLowerInvariant(), " ").Trim();
    }

    private static string Propre(string t) => Espaces().Replace(t, " ").Trim();

    [GeneratedRegex(@"\b(la fin du film|fin du film|la fin de la serie|fin de la serie|fin alternative|denouement|scene finale|derniere scene|derniere sequence|epilogue|meurt|meurent|mourir|mort de|deces de|est tue|est tuee|sont tues|se suicide|revele que|revelation|rebondissement|twist|veritable identite|identite secrete|ending|dies|death of|is killed|plot twist|final scene|spoiler)\b")]
    private static partial Regex Spoil();

    [GeneratedRegex("fin alternative|alternate ending|ending")]
    private static partial Regex SpoilSection();

    private static bool EstSpoil(string texte, string section) => Spoil().IsMatch(Norm(texte)) || SpoilSection().IsMatch(Norm(section));

    private static string CleTexte(string t)
    {
        var n = Norm(t);
        return n.Length > 70 ? n[..70] : n;
    }

    private static JsonObject Anec(string texte, string section, bool spoil, string source)
        => new() { ["texte"] = texte, ["section"] = section, ["spoil"] = spoil, ["source"] = source, ["verifie"] = true };

    /* ---------- Wikipédia : anecdotes et voix françaises de la distribution ---------- */

    [GeneratedRegex("anecdot|autour du film|autour de la serie|production|tournage|genese|developpement|conception|ecriture|scenario|musique|bande originale|effets (speciaux|visuels)|decors|costumes|maquillage|clins? d oeil|references culturelles|erreurs|post production|box office|projet|realisation|creation")]
    private static partial Regex FrOk();

    [GeneratedRegex("synopsis|resume|intrigue|fiche technique|distribution|casting|attribution|choix des|notes|liens externes|voir aussi|bibliographie|critique|accueil critique|episodes|personnages|saisons|diffusion|sortie|exploitation")]
    private static partial Regex FrNon();

    [GeneratedRegex("production|development|filming|casting|pre production|post production|music|soundtrack|score|visual effects|special effects|design|writing|trivia|conception|box office|origins|background")]
    private static partial Regex EnOk();

    [GeneratedRegex("plot|synopsis|cast|reception|critical|references|external links|see also|notes|accolades|episodes|characters|release|marketing")]
    private static partial Regex EnNon();

    [GeneratedRegex("casting|choix des|attribution des roles|distribution|selection|recrutement|interpretation|interpretes|acteurs|comediens|preparation|tournage|production|anecdot|autour du film|autour de la serie|genese|developpement")]
    private static partial Regex ActeursFr();

    [GeneratedRegex("casting|cast|performance|role|filming|production|development|pre production|background|trivia")]
    private static partial Regex ActeursEn();

    [GeneratedRegex("synopsis|resume|intrigue|liens externes|voir aussi|notes|references|bibliographie")]
    private static partial Regex ActeursNon();

    [GeneratedRegex("distribution|acteurs|interpretes|voix|doublage|personnages|casting")]
    private static partial Regex Distrib();

    [GeneratedRegex("technique|attribution|choix")]
    private static partial Regex DistribNon();

    [GeneratedRegex(@"\[\d+\]|\[réf\.[^\]]*\]|\[note \d+\]|\[citation needed\]")]
    private static partial Regex Renvois();

    [GeneratedRegex(@"\[[^\]]*\]")]
    private static partial Regex Crochets();

    [GeneratedRegex(@"V\.?\s?F\.?(?:\s?[A-Za-zÀ-ÿ.]*)?\s*:\s*([^;)\]]+)")]
    private static partial Regex Vf();

    [GeneratedRegex(@"\)\s*(?::|—|–)\s*(.+)$")]
    private static partial Regex ApresParenthese();

    [GeneratedRegex(@"[:—–-]\s*$")]
    private static partial Regex FinPonctuation();

    [GeneratedRegex(@"\s*(?:,|\bet\b)\s*$")]
    private static partial Regex FinListe();

    [GeneratedRegex(@"^(non |pas |inconnu|\?)", RegexOptions.IgnoreCase)]
    private static partial Regex VfInconnue();

    [GeneratedRegex(@"\s*\(.*$")]
    private static partial Regex DepuisParenthese();

    [GeneratedRegex(@"\s:\s")]
    private static partial Regex DeuxPoints();

    private static readonly string[] AOter = { "style", "table", "figure", ".thumb", ".infobox", ".navbox", ".bandeau", ".mw-editsection", ".noprint", ".hatnote", ".mw-empty-elt", ".homonymie" };

    private async Task<Noeud?> PageWiki(string langue, string titre, CancellationToken annulation)
    {
        var r = await WikiApi(langue, "action=parse&page=" + P(titre) + "&prop=text&redirects=1&disableeditsection=1&disabletoc=1", annulation).ConfigureAwait(false);
        var h = S(r?["parse"]?["text"]?["*"]);
        if (h == null)
        {
            return null;
        }

        var doc = Noeud.Lire(h);
        return doc.Premier(".mw-parser-output") ?? doc;
    }

    private static Noeud? Titre(Noeud n, params string[] niveaux)
        => n.Est(niveaux) ? n : n.Est(".mw-heading") ? n.Premier(niveaux) : null;

    private static bool AReference(Noeud n) => n.Descendants().Any(d => d.Est(".reference"));

    private async Task<(JsonArray Anecdotes, JsonObject Voix)> LireWiki(string langue, string titre, CancellationToken annulation)
    {
        var (a, v, _) = await LireWikiComplet(langue, titre, annulation).ConfigureAwait(false);
        return (a, v);
    }

    /// <summary>Comme lireWiki du thème : anecdotes, voix de la distribution et paragraphes sourcés sur les acteurs.</summary>
    private async Task<(JsonArray Anecdotes, JsonObject Voix, List<JsonObject> Casting)> LireWikiComplet(string langue, string titre, CancellationToken annulation)
    {
        var anecdotes = new JsonArray();
        var voix = new JsonObject();
        var casting = new List<JsonObject>();
        var racine = await PageWiki(langue, titre, annulation).ConfigureAwait(false);
        if (racine == null)
        {
            return (anecdotes, voix, casting);
        }

        racine.Retirer(AOter);
        var fr = langue == "fr";
        var titres = new string?[8];
        string section = string.Empty;
        bool garde = false, distrib = false, parActeurs = false;
        var ordre = new JsonArray();
        foreach (var n in racine.Elements.ToList())
        {
            var tete = Titre(n, "h2", "h3", "h4");
            if (tete != null)
            {
                var niveau = tete.Nom[1] - '0';
                titres[niveau] = tete.TexteComplet().Trim();
                for (var k = niveau + 1; k < titres.Length; k++)
                {
                    titres[k] = null;
                }

                section = titres[niveau]!;
                var chaine = string.Join(" / ", titres.Where(t => !string.IsNullOrEmpty(t)).Select(Norm));
                garde = (fr ? FrOk() : EnOk()).IsMatch(chaine) && !(fr ? FrNon() : EnNon()).IsMatch(Norm(section)) && !(fr ? FrNon() : EnNon()).IsMatch(Norm(titres[2] ?? string.Empty));
                distrib = fr && Distrib().IsMatch(chaine) && !DistribNon().IsMatch(chaine);
                parActeurs = (fr ? ActeursFr() : ActeursEn()).IsMatch(chaine) && !ActeursNon().IsMatch(Norm(section));
                continue;
            }

            // Paragraphes sourcés des sections sur les acteurs (pas les lignes de la liste des rôles)
            if (parActeurs && casting.Count < 60)
            {
                var lotA = n.Est("p") ? new List<Noeud> { n } : n.Est("ul", "ol") ? n.Elements.Where(e => e.Est("li")).ToList() : new List<Noeud>();
                foreach (var m in lotA)
                {
                    if (!AReference(m))
                    {
                        continue;
                    }

                    var c = m.Copie();
                    c.Retirer("sup", ".reference", ".citation");
                    var t = Propre(Renvois().Replace(c.TexteComplet(), string.Empty));
                    if (t.Length < (m.Nom == "li" ? 90 : 60))
                    {
                        continue;
                    }

                    casting.Add(Anec(t, section, EstSpoil(t, section), fr ? "Wikipédia" : "Wikipédia (anglais), traduit"));
                }
            }

            if (distrib && n.Est("ul", "ol"))
            {
                foreach (var m in n.Descendants().Where(d => d.Est("li")).ToList())
                {
                    var c = m.Copie();
                    c.Retirer("ul", "ol", "sup", ".reference");
                    var t = Propre(Crochets().Replace(c.TexteComplet(), string.Empty));
                    if (t.Length < 3 || t.Length > 400)
                    {
                        continue;
                    }

                    var vf = Vf().Match(t);
                    var teteT = t.Split('(')[0];
                    string acteur;
                    var role = string.Empty;
                    if (DeuxPoints().IsMatch(teteT))
                    {
                        var morceaux = DeuxPoints().Split(teteT);
                        acteur = morceaux[0];
                        role = string.Join(" : ", morceaux.Skip(1));
                    }
                    else
                    {
                        acteur = teteT;
                        var apres = ApresParenthese().Match(t);
                        role = apres.Success ? apres.Groups[1].Value : string.Empty;
                    }

                    acteur = FinPonctuation().Replace(acteur, string.Empty).Trim();
                    var nom = Norm(acteur);
                    if (nom.Length < 3 || acteur.Split(' ').Length > 6)
                    {
                        continue;
                    }

                    var vfTexte = vf.Success ? FinListe().Replace(Propre(vf.Groups[1].Value), string.Empty).Trim() : string.Empty;
                    if (VfInconnue().IsMatch(vfTexte))
                    {
                        vfTexte = string.Empty;
                    }

                    var avant = voix[nom] as JsonObject;
                    if (avant == null)
                    {
                        ordre.Add(nom);
                    }

                    voix[nom] = new JsonObject
                    {
                        ["nom"] = acteur,
                        ["vf"] = vfTexte.Length > 0 ? vfTexte : (S(avant?["vf"]) ?? string.Empty),
                        ["role"] = DepuisParenthese().Replace(role, string.Empty).Trim()
                    };
                }
            }

            if (!garde)
            {
                continue;
            }

            var lot = n.Est("p") ? new List<Noeud> { n } : n.Est("ul", "ol") ? n.Elements.Where(e => e.Est("li")).ToList() : new List<Noeud>();
            foreach (var m in lot)
            {
                if (!AReference(m))
                {
                    continue;   // pas de source : on ne le garde pas
                }

                var c = m.Copie();
                c.Retirer("sup", ".reference", ".citation");
                var t = Propre(Renvois().Replace(c.TexteComplet(), string.Empty));
                if (t.Length < 70 || anecdotes.Count >= 30)
                {
                    continue;
                }

                anecdotes.Add(Anec(t, section, EstSpoil(t, section), fr ? "Wikipédia" : "Wikipédia (anglais), traduit"));
            }
        }

        voix["_ordre"] = ordre;
        return (anecdotes, voix, casting);
    }

    /* ---------- Les acteurs dans ce film (ac1), comme acteursDuFilm du thème ---------- */

    private sealed record NomCherche(string Cle, List<string> Formes);

    private static List<NomCherche> NomsCherches(IEnumerable<string> noms)
    {
        var liste = noms.Take(40).ToList();
        var derniers = new Dictionary<string, int>();
        foreach (var n in liste)
        {
            var t = Norm(n).Split(' ');
            derniers[t[^1]] = derniers.GetValueOrDefault(t[^1]) + 1;
        }

        return liste.Select(n =>
        {
            var c = Norm(n);
            var t = c.Split(' ');
            var formes = new List<string> { c };
            if (t.Length > 1 && t[^1].Length >= 5 && derniers[t[^1]] == 1)
            {
                formes.Add(t[^1]);
            }

            return new NomCherche(c, formes);
        }).Where(x => x.Cle.Length >= 4).ToList();
    }

    private static List<NomCherche> Cites(string texte, List<NomCherche> noms)
    {
        var t = " " + Norm(texte) + " ";
        return noms.Where(x => x.Formes.Any(f => t.Contains(" " + f + " ", StringComparison.Ordinal))).ToList();
    }

    private async Task<JsonObject> ActeursDuFilm(IEnumerable<string> nomsCast, IEnumerable<JsonNode> francais, IEnumerable<JsonObject> anglais, CancellationToken annulation)
    {
        var noms = NomsCherches(nomsCast);
        var res = new Dictionary<string, List<JsonObject>>();
        void Ajouter(JsonNode x, List<NomCherche> qui)
        {
            if (qui.Count == 0 || qui.Count >= 4)
            {
                return;   // un texte qui cite 4 acteurs ou plus est une simple liste de la distribution
            }

            var texte = S(x["texte"]) ?? string.Empty;
            foreach (var q in qui)
            {
                if (!res.TryGetValue(q.Cle, out var l))
                {
                    res[q.Cle] = l = new List<JsonObject>();
                }

                if (l.Count < 5 && !l.Any(y => CleTexte(S(y["texte"]) ?? string.Empty) == CleTexte(texte)))
                {
                    l.Add(new JsonObject { ["texte"] = texte, ["section"] = S(x["section"]), ["source"] = S(x["source"]), ["spoil"] = x["spoil"]?.GetValue<bool>() ?? false });
                }
            }
        }

        foreach (var x in francais)
        {
            Ajouter(x, Cites(S(x["texte"]) ?? string.Empty, noms));
        }

        var choix = anglais.Where(x => Cites(S(x["texte"]) ?? string.Empty, noms) is { Count: > 0 and < 4 }).Take(24).ToList();
        if (choix.Count > 0)
        {
            var tr = await Traduire(choix.Select(x => S(x["texte"]) ?? string.Empty).ToList(), annulation).ConfigureAwait(false);
            for (var i = 0; i < choix.Count; i++)
            {
                if (tr[i] == null)
                {
                    continue;
                }

                var spoil = (choix[i]["spoil"]?.GetValue<bool>() ?? false) || EstSpoil(tr[i]!, string.Empty);
                Ajouter(Anec(tr[i]!, "Casting", spoil, S(choix[i]["source"]) ?? "Wikipédia (anglais), traduit"), Cites(S(choix[i]["texte"]) ?? string.Empty, noms));
            }
        }

        var o = new JsonObject();
        foreach (var kv in res)
        {
            o[kv.Key] = new JsonArray(kv.Value.Select(v => (JsonNode)v).ToArray());
        }

        return o;
    }

    /* ---------- Sources supplémentaires (ex1) : IMDb, articles, Cinecdote, AlloDoublage, Planète Jeunesse ---------- */

    private async Task<T> Sur<T>(Func<Task<T>> f, T vide, CancellationToken annulation)
    {
        try
        {
            return await f().ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (annulation.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _log.LogDebug(ex, "WolfFlix : source supplémentaire en échec");
            return vide;
        }
    }

    [GeneratedRegex(@"\s*\((voice|voix|uncredited|non crédité)[^)]*\)", RegexOptions.IgnoreCase)]
    private static partial Regex RoleNote();

    /// <summary>
    /// Sources supplémentaires d'une œuvre, gardées sous ex1: { anec, acteurs, vf }. Tout est en français :
    /// les textes anglais (IMDb, Screen Rant…) sont traduits, et ceux qui ne le sont pas sont laissés de côté.
    /// </summary>
    private async Task<JsonObject> Extras(BaseItem item, string type, JsonNode? d, List<Acteur> acteurs, CancellationToken annulation)
    {
        var serie = type == "tv";
        var original = S(d?["original_title"]) ?? S(d?["original_name"]) ?? item.OriginalTitle;
        var titreFr = S(d?["title"]) ?? S(d?["name"]) ?? item.Name;
        var titres = new[] { original, item.OriginalTitle, item.Name, titreFr }.Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x!.Trim()).Distinct().ToList();
        var dateSortie = S(d?["release_date"]) ?? S(d?["first_air_date"]) ?? string.Empty;
        int? annee = item.ProductionYear ?? (dateSortie.Length >= 4 && int.TryParse(dateSortie[..4], out var an) ? an : null);
        string? imdb = item.TryGetProviderId(MetadataProvider.Imdb, out var i0) && !string.IsNullOrEmpty(i0) ? i0 : S(d?["external_ids"]?["imdb_id"]);
        var cfg = Plugin.Instance?.Configuration;
        var avecImdb = cfg?.ImdbAnecdotes != false && !string.IsNullOrEmpty(imdb);
        var avecArticles = cfg?.ArticlesWeb != false;
        var genres = ((d?["genres"] as JsonArray) ?? new JsonArray()).Select(g => g?["id"]?.GetValue<int>() ?? 0).ToList();
        var animation = genres.Contains(16) || genres.Contains(10762) || item.Genres.Any(g => Norm(g) is "animation" or "enfants" or "kids" or "familial" or "family");

        var triviaT = avecImdb ? Sur(() => _sources.ImdbAnecdotes(imdb!, annulation), new List<TexteTrouve>(), annulation) : Task.FromResult(new List<TexteTrouve>());
        var repT = avecImdb ? Sur(() => _sources.ImdbRepliques(imdb!, annulation), new List<Replique>(), annulation) : Task.FromResult(new List<Replique>());
        var gensT = avecImdb ? Sur(() => _sources.ImdbActeurs(imdb!, titres, annulation), new Dictionary<string, List<TexteTrouve>>(), annulation) : Task.FromResult(new Dictionary<string, List<TexteTrouve>>());
        var artT = avecArticles ? Sur(() => _sources.Articles(new[] { (original ?? titreFr)! }.Concat(titres).ToList(), titreFr, annee, serie, annulation), new List<TexteTrouve>(), annulation) : Task.FromResult(new List<TexteTrouve>());
        var cinT = Sur(() => _sources.Cinecdote(titres, annee, serie, annulation), new List<TexteTrouve>(), annulation);
        var alloT = Sur(() => _sources.AlloDoublage(titres, annee, serie, annulation), new Dictionary<string, string>(), annulation);
        var pjT = animation ? Sur(() => _sources.PlaneteJeunesse(new[] { titreFr, item.Name, original }.Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x!), annee, annulation), new Dictionary<string, string>(), annulation) : Task.FromResult(new Dictionary<string, string>());
        await Task.WhenAll(triviaT, repT, gensT, artT, cinT, alloT, pjT).ConfigureAwait(false);
        var trivia = await triviaT.ConfigureAwait(false);
        var repliques = await repT.ConfigureAwait(false);
        var gens = await gensT.ConfigureAwait(false);
        var articles = await artT.ConfigureAwait(false);

        // Textes anglais à traduire, en une fois (au plus ~70)
        var en = new List<(string Cle, TexteTrouve T)>();
        en.AddRange(trivia.Take(20).Select(t => ("t", t)));
        en.AddRange(articles.Where(a => a.Anglais).Take(15).Select(t => ("a", t)));
        var parActeur = gens.SelectMany(kv => kv.Value.Select(t => (Nom: kv.Key, T: t))).Take(15).ToList();
        var reps = repliques.Take(8).ToList();
        var aTraduire = en.Select(x => x.T.Texte).Concat(en.Where(x => x.Cle == "a").Select(x => x.T.Section))
            .Concat(parActeur.Select(x => x.T.Texte)).Concat(reps.Select(r => r.Texte)).ToList();
        var tr = aTraduire.Count > 0 ? await Traduire(aTraduire, annulation).ConfigureAwait(false) : new List<string?>();
        string? Tr(int i) => i < tr.Count ? tr[i] : null;

        var anec = new List<JsonObject>();
        foreach (var c in await cinT.ConfigureAwait(false))
        {
            anec.Add(Anec(c.Texte, c.Section, EstSpoil(c.Texte, c.Section), c.Source));
        }

        foreach (var a in articles.Where(a => !a.Anglais))
        {
            anec.Add(Anec(a.Texte, a.Section, EstSpoil(a.Texte, a.Section), a.Source));
        }

        var iSection = en.Count;
        for (var i = 0; i < en.Count; i++)
        {
            var x = en[i].T;
            var section = "Le saviez-vous ?";
            if (en[i].Cle == "a")
            {
                section = Tr(iSection) ?? "Coulisses";
                iSection++;
            }

            var t = Tr(i);
            if (t == null)
            {
                continue;   // pas de traduction : on ne montre pas l'anglais
            }

            anec.Add(Anec(t, section, x.Spoil || EstSpoil(t, section), x.Source));
        }

        var vus = new HashSet<string>();
        var anecdotes = anec.Where(x => vus.Add(CleTexte(S(x["texte"]) ?? string.Empty))).Take(45).ToList();

        // Ce qui concerne chaque acteur : textes qui le nomment, anecdotes de sa fiche IMDb sur ce film, répliques
        var noms = acteurs.Select(a => a.Nom).ToList();
        var parCle = (await ActeursDuFilm(noms, anecdotes, Array.Empty<JsonObject>(), annulation).ConfigureAwait(false))
            .ToDictionary(kv => kv.Key, kv => ((kv.Value as JsonArray) ?? new JsonArray()).Select(v => v!.DeepClone().AsObject()).ToList());
        var cleDe = NomsCherches(noms).GroupBy(n => n.Cle).ToDictionary(g => g.Key, g => g.Key);
        void Ajouter(string nomImdb, JsonObject o)
        {
            var cle = Norm(nomImdb);
            if (!cleDe.ContainsKey(cle))
            {
                return;
            }

            if (!parCle.TryGetValue(cle, out var l))
            {
                parCle[cle] = l = new List<JsonObject>();
            }

            if (l.Count < 7 && !l.Any(y => CleTexte(S(y["texte"]) ?? string.Empty) == CleTexte(S(o["texte"]) ?? string.Empty)))
            {
                l.Add(o);
            }
        }

        var debut = en.Count + en.Count(x => x.Cle == "a");
        for (var i = 0; i < parActeur.Count; i++)
        {
            var t = Tr(debut + i);
            if (t != null)
            {
                Ajouter(parActeur[i].Nom, new JsonObject { ["texte"] = t, ["section"] = "Anecdote", ["source"] = "IMDb (anglais), traduit", ["spoil"] = parActeur[i].T.Spoil || EstSpoil(t, string.Empty) });
            }
        }

        debut += parActeur.Count;
        var parReplique = new Dictionary<string, int>();
        for (var i = 0; i < reps.Count; i++)
        {
            var t = Tr(debut + i);
            if (t == null)
            {
                continue;
            }

            foreach (var nom in reps[i].Acteurs.Take(2))
            {
                var k = Norm(nom);
                if (parReplique.GetValueOrDefault(k) >= 2)
                {
                    continue;
                }

                parReplique[k] = parReplique.GetValueOrDefault(k) + 1;
                Ajouter(nom, new JsonObject { ["texte"] = "« " + t.Replace("\n", " » « ", StringComparison.Ordinal) + " »", ["section"] = "Réplique culte", ["source"] = "IMDb (anglais), traduit", ["spoil"] = reps[i].Spoil });
            }
        }

        var oActeurs = new JsonObject();
        foreach (var kv in parCle.Where(kv => kv.Value.Count > 0))
        {
            oActeurs[kv.Key] = new JsonArray(kv.Value.Select(v => (JsonNode)v).ToArray());
        }

        // Voix françaises : AlloDoublage (acteur → comédien), Planète Jeunesse (personnage → comédien)
        var vf = new JsonObject();
        var allo = await alloT.ConfigureAwait(false);
        foreach (var a in acteurs)
        {
            var k = Norm(a.Nom);
            if (allo.TryGetValue(k, out var c) && vf[k] == null)
            {
                vf[k] = c;
            }
        }

        var pj = await pjT.ConfigureAwait(false);
        if (pj.Count > 0)
        {
            foreach (var a in acteurs.Take(40))
            {
                var k = Norm(a.Nom);
                if (vf[k] != null)
                {
                    continue;
                }

                foreach (var r in a.Role.Split(" / ").Select(r => Norm(RoleNote().Replace(r, string.Empty))).Where(r => r.Length >= 2))
                {
                    var trouve = pj.FirstOrDefault(p => p.Key == r || (p.Key.Length >= 4 && (r.StartsWith(p.Key + " ", StringComparison.Ordinal) || p.Key.StartsWith(r + " ", StringComparison.Ordinal))));
                    if (trouve.Value != null)
                    {
                        vf[k] = trouve.Value;
                        break;
                    }
                }
            }
        }

        var res = new JsonObject
        {
            ["anec"] = new JsonArray(anecdotes.Select(x => (JsonNode)x).ToArray()),
            ["acteurs"] = oActeurs,
            ["vf"] = vf
        };
        Garder("ex1:" + item.Id.ToString("N"), res);
        return res;
    }

    /// <summary>Pour une fiche ouverte avant le passage de la tâche : sources supplémentaires tout de suite.</summary>
    public Task<JsonNode?> ExtrasPourFiche(Guid id)
    {
        var deja = _fiches.LireMemo("theme|ex1:" + id.ToString("N"), Frais);
        if (deja != null)
        {
            try
            {
                return Task.FromResult(JsonNode.Parse(deja)?["d"]);
            }
            catch (JsonException)
            {
                // relu ci-dessous
            }
        }

        var tache = _extrasEnCours.GetOrAdd(id, _ => Task.Run(async () =>
        {
            try
            {
                var item = _bibliotheque.GetItemById(id);
                if (item is not (Movie or Series))
                {
                    return null;
                }

                // La demande du navigateur peut s'arrêter : le travail continue et sera gardé pour la prochaine fois
                using var limite = new CancellationTokenSource(TimeSpan.FromMinutes(4));
                var (type, d, acteurs) = await DonneesOeuvre(item, limite.Token).ConfigureAwait(false);
                return (JsonNode?)await Extras(item, type, d, acteurs, limite.Token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _log.LogDebug(ex, "WolfFlix : sources supplémentaires impossibles pour {Id}", id);
                return null;
            }
        }, CancellationToken.None));
        _ = tache.ContinueWith(t => _extrasEnCours.TryRemove(new KeyValuePair<Guid, Task<JsonNode?>>(id, t)), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        return tache;
    }

    /* ---------- AlloCiné ---------- */

    [GeneratedRegex("synopsis|regarder|news|acteurs et actrices|infos? techniques?|si vous aimez|casting complet|vod|dvd|blu.?ray|bande.?annonce|critique|spectateurs|presse|seances")]
    private static partial Regex BruitAllocine();

    [GeneratedRegex(@"\s*(Les secrets de tournage des films|Secrets de tournage des films|Trailers des films|Bandes?-annonces des films|Toutes les actus|Back to Top|Actus Tournages|Les films les plus populaires|Prochainement au cin[ée]ma).*$", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex QueueAllocine();

    private async Task<JsonArray> AnecdotesAllocine(string? id, bool serie, CancellationToken annulation)
    {
        var res = new JsonArray();
        if (!long.TryParse(id, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) || n <= 0)
        {
            return res;
        }

        List<Anecdote> l;
        try
        {
            l = await _allocine.Secrets(n, serie, annulation).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (annulation.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return res;
        }

        foreach (var a in l)
        {
            var texte = QueueAllocine().Replace(a.Texte ?? string.Empty, string.Empty).Trim();
            if (BruitAllocine().IsMatch(Norm(a.Titre)) || texte.Length < 40 || texte.Length > 1500)
            {
                continue;
            }

            res.Add(Anec(texte, a.Titre, EstSpoil(texte + " " + a.Titre, string.Empty), "AlloCiné — secrets de tournage"));
        }

        return res;
    }

    /* ---------- Wikidata ---------- */

    private async Task<string?> Qid(BaseItem item, string type, JsonNode? d, CancellationToken annulation)
    {
        var parts = new List<string>();
        if (item.TryGetProviderId(MetadataProvider.Imdb, out var imdb) && ImdbOk().IsMatch(imdb ?? string.Empty))
        {
            parts.Add("{ ?f wdt:P345 \"" + imdb + "\" }");
        }

        if (item.TryGetProviderId(MetadataProvider.Tmdb, out var tm) && Chiffres().IsMatch(tm ?? string.Empty))
        {
            parts.Add("{ ?f wdt:" + (type == "tv" ? "P4983" : "P4947") + " \"" + tm + "\" }");
        }

        if (parts.Count > 0)
        {
            var r = await Sparql("SELECT ?f WHERE { " + string.Join(" UNION ", parts) + " } LIMIT 1", annulation).ConfigureAwait(false);
            var f = S(Liaisons(r).FirstOrDefault()?["f"]?["value"]);
            if (f != null)
            {
                return f.Split('/')[^1];
            }
        }

        return S(d?["external_ids"]?["wikidata_id"]);
    }

    [GeneratedRegex(@"^tt\d+$")]
    private static partial Regex ImdbOk();

    [GeneratedRegex(@"^\d+$")]
    private static partial Regex Chiffres();

    private static List<JsonNode> Valeurs(JsonNode e, string p, bool sansDeprecie = true)
        => ((e["claims"]?[p] as JsonArray) ?? new JsonArray())
            .Where(c => c != null && (!sansDeprecie || S(c["rank"]) != "deprecated"))
            .Select(c => c!["mainsnak"]?["datavalue"]?["value"]).Where(v => v != null).Select(v => v!).ToList();

    private static List<string> Ids(JsonNode e, string p, bool sansDeprecie = true)
        => Valeurs(e, p, sansDeprecie).Select(v => S(v["id"])).Where(x => x != null).Select(x => x!).ToList();

    private static double? Montant(JsonNode? v)
        => double.TryParse(S(v?["amount"]), NumberStyles.Float, CultureInfo.InvariantCulture, out var x) ? x : null;

    private async Task<JsonObject?> InfosWikidata(string? qid, CancellationToken annulation)
    {
        if (string.IsNullOrEmpty(qid))
        {
            return null;
        }

        var r = await Wikidata(new[] { qid }, "sitelinks|claims", annulation).ConfigureAwait(false);
        var e = r?["entities"]?[qid];
        if (e == null || e["missing"] != null)
        {
            return null;
        }

        JsonObject? Nombre(string p)
        {
            var v = Valeurs(e, p).FirstOrDefault();
            var n = Montant(v);
            return n.HasValue && n.Value != 0 ? new JsonObject { ["n"] = Math.Abs(n.Value), ["unite"] = (S(v!["unit"]) ?? string.Empty).Split('/')[^1] } : null;
        }

        var lieux = Ids(e, "P915").Take(6).ToList();
        var apres = Ids(e, "P144").Take(3).ToList();
        var prix = Ids(e, "P166");
        var noms = Ids(e, "P1411");
        var action = Ids(e, "P840").Take(4).ToList();
        var avant = Ids(e, "P155").Take(2).ToList();
        var suite = Ids(e, "P156").Take(2).ToList();
        var date = Valeurs(e, "P577").Select(v => S(v["time"])).Where(x => x != null).OrderBy(x => x, StringComparer.Ordinal).FirstOrDefault();
        int? annee = date != null && int.TryParse(date.TrimStart('+').PadRight(4)[..4], out var a) ? a : null;
        var allo = Valeurs(e, "P1265").Select(S).FirstOrDefault(x => x != null) ?? Valeurs(e, "P1267").Select(S).FirstOrDefault(x => x != null);
        var res = new JsonObject
        {
            ["fr"] = S(e["sitelinks"]?["frwiki"]?["title"]),
            ["en"] = S(e["sitelinks"]?["enwiki"]?["title"]),
            ["allocine"] = allo,
            ["budget"] = Nombre("P2130"),
            ["recettes"] = Nombre("P2142"),
            ["duree"] = Nombre("P2047"),
            ["annee"] = annee,
            ["lieux"] = new JsonArray(),
            ["apres"] = new JsonArray(),
            ["prix"] = prix.Count,
            ["nominations"] = noms.Count,
            ["prixNoms"] = new JsonArray(),
            ["action"] = new JsonArray(),
            ["precede"] = new JsonArray(),
            ["suivi"] = new JsonArray()
        };
        var tous = lieux.Concat(apres).Concat(prix.Take(4)).Concat(action).Concat(avant).Concat(suite).Distinct().ToList();
        if (tous.Count == 0)
        {
            return res;
        }

        var l = await Wikidata(tous, "labels", annulation).ConfigureAwait(false);
        var anglais = new List<string>();
        var nomsLus = new Dictionary<string, (string? Fr, string? En)>();
        foreach (var id in tous)
        {
            var x = l?["entities"]?[id]?["labels"];
            var f = S(x?["fr"]?["value"]);
            var en = f == null ? S(x?["en"]?["value"]) : null;
            if (en != null && !anglais.Contains(en))
            {
                anglais.Add(en);
            }

            nomsLus[id] = (f, en);
        }

        var tr = anglais.Count > 0 ? await Traduire(anglais, annulation).ConfigureAwait(false) : new List<string?>();
        JsonArray Liste(IEnumerable<string> ids)
        {
            var arr = new JsonArray();
            foreach (var id in ids)
            {
                if (!nomsLus.TryGetValue(id, out var n))
                {
                    continue;
                }

                var v = n.Fr ?? (n.En != null ? tr[anglais.IndexOf(n.En)] : null);
                if (!string.IsNullOrEmpty(v))
                {
                    arr.Add(v);
                }
            }

            return arr;
        }

        res["lieux"] = Liste(lieux);
        res["apres"] = Liste(apres);
        res["prixNoms"] = Liste(prix.Take(4));
        res["action"] = Liste(action);
        res["precede"] = Liste(avant);
        res["suivi"] = Liste(suite);
        return res;
    }

    private static string Commons(string fichier) => "https://commons.wikimedia.org/wiki/Special:FilePath/" + fichier.Split('/')[^1] + "?width=300";

    [GeneratedRegex(@"^Q\d+$")]
    private static partial Regex EstQid();

    private async Task<JsonArray> CastWikidata(string? qid, CancellationToken annulation)
    {
        var res = new JsonArray();
        if (string.IsNullOrEmpty(qid))
        {
            return res;
        }

        var r = await Sparql("SELECT ?p ?pLabel ?tmdb ?img WHERE { wd:" + qid + " wdt:P161 ?p . OPTIONAL { ?p wdt:P4985 ?tmdb } OPTIONAL { ?p wdt:P18 ?img } SERVICE wikibase:label { bd:serviceParam wikibase:language \"fr,en\". } }", annulation).ConfigureAwait(false);
        var vus = new HashSet<string>();
        foreach (var b in Liaisons(r))
        {
            var nom = S(b["pLabel"]?["value"]);
            if (nom == null || EstQid().IsMatch(nom) || !vus.Add(Norm(nom)))
            {
                continue;
            }

            var img = S(b["img"]?["value"]);
            res.Add(new JsonObject { ["nom"] = nom, ["tmdb"] = S(b["tmdb"]?["value"]), ["photo"] = img != null ? Commons(img) : null });
        }

        return res;
    }

    /* ---------- Voix françaises habituelles, vérifiées ---------- */

    [GeneratedRegex("voix (francophones|francaises|en francais)|doublage francophone|voix francaise")]
    private static partial Regex SectionVoix();

    [GeneratedRegex(@"quebec|quebecois|canada")]
    private static partial Regex Quebec();

    [GeneratedRegex(@"\bfrance\b|version francaise|\bvf\b")]
    private static partial Regex France();

    [GeneratedRegex("doublage|version|france|quebec|film|serie", RegexOptions.IgnoreCase)]
    private static partial Regex LienExclu();

    [GeneratedRegex(@"\s*\([^)]*\)\s*$")]
    private static partial Regex ParentheseFinale();

    private async Task<List<string>> VoixHabituelles(string titre, CancellationToken annulation)
    {
        var r = await WikiApi("fr", "action=parse&page=" + P(titre) + "&prop=sections&redirects=1", annulation).ConfigureAwait(false);
        var s = (r?["parse"]?["sections"] as JsonArray)?.FirstOrDefault(x => SectionVoix().IsMatch(Norm(S(x?["line"]))));
        var index = S(s?["index"]);
        if (index == null)
        {
            return new List<string>();
        }

        var r2 = await WikiApi("fr", "action=parse&page=" + P(titre) + "&prop=text&section=" + P(index) + "&redirects=1&disableeditsection=1", annulation).ConfigureAwait(false);
        var h = S(r2?["parse"]?["text"]?["*"]);
        if (h == null)
        {
            return new List<string>();
        }

        var doc = Noeud.Lire(h);
        doc.Retirer("sup", ".reference", "style");
        var quebec = false;
        var noms = new List<string>();
        foreach (var n in doc.Parcours())
        {
            if (n.EstTexte)
            {
                var t = Norm(n.Texte);
                if (Quebec().IsMatch(t))
                {
                    quebec = true;
                }
                else if (France().IsMatch(t))
                {
                    quebec = false;
                }
            }
            else if (n.Nom == "a" && !quebec)
            {
                var ti = n.Attr("title");
                if (ti != null && !ti.Contains(':', StringComparison.Ordinal) && !LienExclu().IsMatch(ti) && !noms.Contains(ti))
                {
                    noms.Add(ti);
                }
            }
        }

        return noms.Take(4).ToList();
    }

    private static Dictionary<string, string> Renvoyes(JsonNode? q)
    {
        var vers = new Dictionary<string, string>();
        foreach (var x in ((q?["normalized"] as JsonArray) ?? new JsonArray()).Concat((q?["redirects"] as JsonArray) ?? new JsonArray()))
        {
            var de = S(x?["from"]);
            var a = S(x?["to"]);
            if (de != null && a != null)
            {
                vers[a] = vers.TryGetValue(de, out var avant) ? avant : de;
            }
        }

        return vers;
    }

    private static string Origine(Dictionary<string, string> vers, string titre)
    {
        var o = titre;
        for (var n = 0; n < 3 && vers.TryGetValue(o, out var v); n++)
        {
            o = v;
        }

        return o;
    }

    private async Task<JsonObject> VoixDeduites(List<string> idsTmdb, string? titreOeuvre, CancellationToken annulation)
    {
        var res = new JsonObject();
        var cibles = idsTmdb.Take(16).ToList();
        if (string.IsNullOrEmpty(titreOeuvre) || cibles.Count == 0)
        {
            return res;
        }

        var r = await Sparql("SELECT ?t ?nom WHERE { VALUES ?t { " + string.Join(' ', cibles.Select(c => "\"" + c + "\"")) + " } ?p wdt:P4985 ?t . ?a schema:about ?p ; schema:isPartOf <https://fr.wikipedia.org/> ; schema:name ?nom . }", annulation).ConfigureAwait(false);
        var titres = new Dictionary<string, string>();
        foreach (var b in Liaisons(r))
        {
            var t = S(b["t"]?["value"]);
            var nom = S(b["nom"]?["value"]);
            if (t != null && nom != null)
            {
                titres[t] = nom;
            }
        }

        var ids = titres.Keys.ToList();
        var listes = new List<string>[ids.Count];
        await Parallel.ForEachAsync(Enumerable.Range(0, ids.Count), new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = annulation }, async (i, jeton) =>
        {
            listes[i] = await VoixHabituelles(titres[ids[i]], jeton).ConfigureAwait(false);
        }).ConfigureAwait(false);
        var candidats = listes.Where(l => l != null).SelectMany(l => l).Distinct().ToList();
        if (candidats.Count == 0)
        {
            return res;
        }

        var confirme = new Dictionary<string, string>();
        for (var i = 0; i < candidats.Count; i += 45)
        {
            var lot = candidats.Skip(i).Take(45);
            var r2 = await WikiApi("fr", "action=query&titles=" + P(string.Join('|', lot)) + "&prop=links&pltitles=" + P(titreOeuvre) + "&pllimit=max&redirects=1", annulation).ConfigureAwait(false);
            var q2 = r2?["query"];
            if (q2?["pages"] is not JsonObject pages)
            {
                continue;
            }

            var vers = Renvoyes(q2);
            foreach (var pg in pages)
            {
                if (pg.Value?["links"] is JsonArray liens && liens.Count > 0 && S(pg.Value["title"]) is { } ti)
                {
                    confirme[Origine(vers, ti)] = ti;
                }
            }
        }

        for (var i = 0; i < ids.Count; i++)
        {
            foreach (var c in listes[i] ?? new List<string>())
            {
                if (confirme.TryGetValue(c, out var t))
                {
                    res[ids[i]] = ParentheseFinale().Replace(t, string.Empty);
                    break;
                }
            }
        }

        return res;
    }

    /* ---------- Photos manquantes ---------- */

    [GeneratedRegex("acteur|actrice|comedien|comedienne|doubl|chanteu|humoriste|realisat|mannequin|animat|cascadeu|danseu|personnalite|presentat")]
    private static partial Regex MetierFr();

    [GeneratedRegex("actor|actress|comedian|singer|voice|director|model|personality|stunt|dancer|presenter")]
    private static partial Regex MetierEn();

    private async Task<JsonObject> PhotosWikidata(List<string> ids, CancellationToken annulation)
    {
        var m = new JsonObject();
        if (ids.Count == 0)
        {
            return m;
        }

        var r = await Sparql("SELECT ?t ?img WHERE { VALUES ?t { " + string.Join(' ', ids.Select(i => "\"" + i + "\"")) + " } ?p wdt:P4985 ?t; wdt:P18 ?img. }", annulation).ConfigureAwait(false);
        foreach (var b in Liaisons(r))
        {
            var t = S(b["t"]?["value"]);
            var img = S(b["img"]?["value"]);
            if (t != null && img != null)
            {
                m[t] = Commons(img);
            }
        }

        return m;
    }

    private async Task<JsonObject> PhotosWikipedia(List<string> noms, CancellationToken annulation)
    {
        var res = new JsonObject();
        foreach (var langue in new[] { "fr", "en" })
        {
            var liste = noms.Where(n => !res.ContainsKey(Norm(n))).ToList();
            for (var i = 0; i < liste.Count; i += 45)
            {
                var r = await WikiApi(langue, "action=query&titles=" + P(string.Join('|', liste.Skip(i).Take(45))) + "&prop=pageimages|description&pithumbsize=300&redirects=1", annulation).ConfigureAwait(false);
                var q = r?["query"];
                if (q?["pages"] is not JsonObject pages)
                {
                    continue;
                }

                var vers = Renvoyes(q);
                foreach (var pg in pages)
                {
                    var src = S(pg.Value?["thumbnail"]?["source"]);
                    if (src == null || !(langue == "fr" ? MetierFr() : MetierEn()).IsMatch(Norm(S(pg.Value!["description"]))))
                    {
                        continue;
                    }

                    var o = Norm(Origine(vers, S(pg.Value["title"]) ?? string.Empty));
                    if (o.Length > 0)
                    {
                        res[o] = src;
                    }
                }
            }
        }

        return res;
    }

    /* ---------- Rôles anglais ---------- */

    [GeneratedRegex(@"\b(the|of|and|with|man|woman|girl|boy|guy|lady|soldier|survivor|infected|attendant|captain|team|suit|father|mother|son|daughter|wife|husband|friend|doctor|nurse|police|officer|guard|driver|student|teacher|manager|worker|zombie|passenger|old|young|chief|general|colonel|reporter|customer|staff|member|leader|boss|agent|security|resident|local|guest|maid|criminal|rebel|force|unit|operations|head|director|cop|detective|uncredited|voice|himself|herself|embarrassing|youth|earphones|baseball|mountaineering|homeless|pregnant|conductor|controller|operator|army|military|special|hospital|company|player|fan|kid|child|children|crowd|bystander|villager|waiter|waitress|bartender|singer|dancer|thug|henchman|prisoner|scientist|pilot|king|queen|prince|princess|lord|sir|mr|mrs|miss)\b", RegexOptions.IgnoreCase)]
    private static partial Regex Anglais();

    /// <summary>Comme roleFr() du thème.</summary>
    private static string RoleFr(string r)
    {
        r = Regex.Replace(r, @"\(voice\)", "(voix)", RegexOptions.IgnoreCase);
        r = Regex.Replace(r, @"\(uncredited\)", "(non crédité)", RegexOptions.IgnoreCase);
        r = Regex.Replace(r, @"\(archive footage\)", "(images d’archive)", RegexOptions.IgnoreCase);
        r = Regex.Replace(r, "^(himself|herself|self)$", "Lui-même", RegexOptions.IgnoreCase);
        r = Regex.Replace(r, "^narrator$", "Narrateur", RegexOptions.IgnoreCase);
        return Regex.Replace(r, "^additional voices?$", "Voix additionnelles", RegexOptions.IgnoreCase);
    }

    /* ---------- Une œuvre ---------- */

    private sealed record Acteur(string Nom, string Tmdb, string Role, bool Photo);

    /// <summary>Prépare la fiche d'un film ou d'une série. Rend vrai si quelque chose a été (re)fait.</summary>
    /// <summary>Données TMDB de l'œuvre (fiche + distribution), comme le thème les lit.</summary>
    private async Task<(string Type, JsonNode? D, List<Acteur> Acteurs)> DonneesOeuvre(BaseItem item, CancellationToken annulation)
    {
        var type = item is Series ? "tv" : "movie";

        // TMDB (gardé aussi pour le thème : la fiche n'attend plus TMDB)
        string? tm = item.TryGetProviderId(MetadataProvider.Tmdb, out var t0) && Chiffres().IsMatch(t0 ?? string.Empty) ? t0 : null;
        if (tm == null)
        {
            string? imdb = item.TryGetProviderId(MetadataProvider.Imdb, out var i0) ? i0 : null;
            string? tvdb = item.TryGetProviderId(MetadataProvider.Tvdb, out var v0) ? v0 : null;
            string? chemin = !string.IsNullOrEmpty(imdb) ? "find/" + imdb : !string.IsNullOrEmpty(tvdb) ? "find/" + tvdb : null;
            if (chemin != null)
            {
                var f = await Tmdb(chemin, null, !string.IsNullOrEmpty(imdb) ? "imdb_id" : "tvdb_id", null, null, annulation).ConfigureAwait(false);
                tm = f?[type == "tv" ? "tv_results" : "movie_results"] is JsonArray res && res.Count > 0 ? res[0]?["id"]?.ToJsonString() : null;
            }
        }

        JsonNode? d = tm == null ? null : await Tmdb(type + "/" + tm, "fr-FR", null, (type == "tv" ? "aggregate_credits,content_ratings" : "credits,release_dates") + ",images,external_ids,keywords", "fr,en,null", annulation).ConfigureAwait(false);
        var acteurs = new List<Acteur>();
        foreach (var c in ((d?[type == "tv" ? "aggregate_credits" : "credits"]?["cast"] as JsonArray) ?? new JsonArray()).Where(c => c != null))
        {
            var nom = S(c!["name"]);
            var pid = c["id"]?.ToJsonString();
            if (nom == null || pid == null)
            {
                continue;
            }

            var role = type == "tv"
                ? string.Join(" / ", ((c["roles"] as JsonArray) ?? new JsonArray()).Select(r => S(r?["character"])).Where(x => !string.IsNullOrEmpty(x)).Take(2))
                : S(c["character"]) ?? string.Empty;
            acteurs.Add(new Acteur(nom, pid, role, S(c["profile_path"]) != null));
        }

        return (type, d, acteurs);
    }

    public async Task<bool> Oeuvre(BaseItem item, HashSet<string> personnes, bool forcer, CancellationToken annulation)
    {
        var id = item.Id.ToString("N");
        var cles = new[] { "f6:", "vf4:", "vf5:", "ph1:", "ro1:", "ac1:" }.Select(c => c + id).ToList();
        var dejaPret = !forcer && cles.All(Pret);
        var extrasPrets = !forcer && Pret("ex1:" + id);
        var (type, d, acteurs) = await DonneesOeuvre(item, annulation).ConfigureAwait(false);
        foreach (var a in acteurs.Take(12))
        {
            personnes.Add(a.Tmdb);
        }

        if (dejaPret)
        {
            if (extrasPrets)
            {
                return false;
            }

            await Extras(item, type, d, acteurs, annulation).ConfigureAwait(false);
            return true;
        }

        // Fiche rassemblée (f6), exactement comme le thème la garde
        var qid = await Qid(item, type, d, annulation).ConfigureAwait(false);
        var wd = await InfosWikidata(qid, annulation).ConfigureAwait(false);
        var frT = S(wd?["fr"]);
        var enT = S(wd?["en"]);
        var wikiFrT = frT != null ? LireWikiComplet("fr", frT, annulation) : Task.FromResult((new JsonArray(), new JsonObject(), new List<JsonObject>()));
        // Wikipédia anglais lu une seule fois (anecdotes de secours ET paragraphes sur les acteurs)
        var wikiEnT = enT != null ? LireWikiComplet("en", enT, annulation) : Task.FromResult((new JsonArray(), new JsonObject(), new List<JsonObject>()));
        var alloT = AnecdotesAllocine(S(wd?["allocine"]), type == "tv", annulation);
        var castT = CastWikidata(qid, annulation);
        await Task.WhenAll(wikiFrT, alloT, castT).ConfigureAwait(false);
        var (anecWiki, voixWiki, castingFr) = await wikiFrT.ConfigureAwait(false);
        var allo = await alloT.ConfigureAwait(false);
        var casting = await castT.ConfigureAwait(false);

        var liste = allo.Select(x => x!.DeepClone()).Concat(anecWiki.Select(x => x!.DeepClone())).ToList();
        if (liste.Count < 6 && enT != null)
        {
            // Peu d'anecdotes en français : celles de Wikipédia en anglais, traduites
            var (en, _, _) = await wikiEnT.ConfigureAwait(false);
            var choix = en.Take(Math.Max(0, 16 - liste.Count)).Select(x => x!).ToList();
            var tr = await Traduire(choix.Select(x => S(x["texte"]) ?? string.Empty).Concat(choix.Select(x => S(x["section"]) ?? string.Empty)).ToList(), annulation).ConfigureAwait(false);
            for (var i = 0; i < choix.Count; i++)
            {
                if (tr[i] == null)
                {
                    continue;   // pas de traduction : on ne montre pas l'anglais
                }

                var spoil = (choix[i]["spoil"]?.GetValue<bool>() ?? false) || EstSpoil(tr[i]!, string.Empty);
                liste.Add(Anec(tr[i]!, tr[choix.Count + i] ?? "Production", spoil, S(choix[i]["source"]) ?? "Wikipédia (anglais), traduit"));
            }
        }

        var vus = new HashSet<string>();
        var anecdotes = new JsonArray(liste.Where(x => vus.Add(CleTexte(S(x["texte"]) ?? string.Empty))).Take(36).ToArray());
        Garder("f6:" + id, new JsonObject
        {
            ["wd"] = wd,
            ["anecWiki"] = anecWiki,
            ["voix"] = voixWiki,
            ["anecAllo"] = allo,
            ["casting"] = casting,
            ["anecdotes"] = anecdotes
        });

        // Les acteurs dans ce film (ac1) : textes sourcés qui nomment un acteur de la distribution
        var (_, _, castingEn) = await wikiEnT.ConfigureAwait(false);
        Garder("ac1:" + id, await ActeursDuFilm(
            acteurs.Select(a => a.Nom),
            allo.Concat(anecdotes).Concat(castingFr).Where(x => x != null).Select(x => x!),
            castingEn,
            annulation).ConfigureAwait(false));

        // Voix françaises habituelles vérifiées (vf4) : acteurs dont la page du film ne donne pas déjà la voix
        bool VfConnue(Acteur a) => voixWiki[Norm(a.Nom)] is JsonObject v && !string.IsNullOrEmpty(S(v["vf"]));
        Garder("vf4:" + id, await VoixDeduites(acteurs.Where(a => !VfConnue(a)).Select(a => a.Tmdb).ToList(), frT, annulation).ConfigureAwait(false));

        // Wiki Doublage francophone (vf5) : ici sans limite de temps, donc plus complet que depuis la fiche
        var titres = new[] { item.Name, S(d?["original_title"]) ?? S(d?["original_name"]), S(d?["title"]) ?? S(d?["name"]) }
            .Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x!).Distinct().Take(4).ToList();
        var dateSortie = S(d?["release_date"]) ?? S(d?["first_air_date"]) ?? string.Empty;
        int? annee = item.ProductionYear ?? (dateSortie.Length >= 4 && int.TryParse(dateSortie[..4], out var an) ? an : null);
        var vf5 = new ConcurrentDictionary<string, string>();
        var noms = acteurs.Take(16).Select(a => a.Nom).Where(n => LatinOk().IsMatch(n)).Distinct().ToList();
        if (titres.Count > 0)
        {
            await Parallel.ForEachAsync(noms, new ParallelOptions { MaxDegreeOfParallelism = 3, CancellationToken = annulation }, async (n, jeton) =>
            {
                var c = await _wikiDoublage.Trouver(n, titres, annee, jeton).ConfigureAwait(false);
                if (c != null)
                {
                    vf5[Norm(n)] = c;
                }
            }).ConfigureAwait(false);
        }

        var o5 = new JsonObject();
        foreach (var kv in vf5)
        {
            o5[kv.Key] = kv.Value;
        }

        Garder("vf5:" + id, o5);

        // Photos manquantes (ph1) : Wikidata par identifiant TMDB, puis image de l'article Wikipédia du même nom
        var sansPhoto = acteurs.Where(a => !a.Photo).ToList();
        var ph = await PhotosWikidata(sansPhoto.Take(80).Select(a => a.Tmdb).ToList(), annulation).ConfigureAwait(false);
        var nomsSans = sansPhoto.Where(a => !ph.ContainsKey(a.Tmdb)).Select(a => a.Nom)
            .Concat(casting.Where(c => c?["photo"] == null && c?["tmdb"] == null).Select(c => S(c!["nom"]) ?? string.Empty))
            .Where(n => n.Length > 0).Distinct().Take(90).ToList();
        var pn = await PhotosWikipedia(nomsSans, annulation).ConfigureAwait(false);
        Garder("ph1:" + id, new JsonObject { ["t"] = ph, ["n"] = pn });

        // Rôles en anglais (ro1), traduits
        var roles = acteurs.Select(a => RoleFr(a.Role)).Where(r => r.Length > 0 && Anglais().IsMatch(r)).Distinct().Take(80).ToList();
        var trR = roles.Count > 0 ? await Traduire(roles, annulation).ConfigureAwait(false) : new List<string?>();
        var ro = new JsonObject();
        for (var i = 0; i < roles.Count; i++)
        {
            if (trR[i] != null)
            {
                ro[roles[i]] = trR[i];
            }
        }

        Garder("ro1:" + id, ro);
        if (!extrasPrets)
        {
            await Extras(item, type, d, acteurs, annulation).ConfigureAwait(false);
        }

        return true;
    }

    [GeneratedRegex("[a-z]", RegexOptions.IgnoreCase)]
    private static partial Regex LatinOk();

    /* ---------- Une personne (fiche acteur) ---------- */

    [GeneratedRegex("biographie|jeunesse|enfance|debuts|carriere|vie privee|vie personnelle|engagement|famille|formation|anecdote|autour|parcours|reconnaissance")]
    private static partial Regex PersOk();

    [GeneratedRegex("filmographie|theatre|distinctions|notes|references|liens|voir aussi|bibliographie|discographie|television|clips|jeux video|doublage")]
    private static partial Regex PersNon();

    [GeneratedRegex("voix francophones|voix francaises|doublage")]
    private static partial Regex PersVoix();

    [GeneratedRegex("early life|career|personal life|background|education|other work|activism|philanthropy")]
    private static partial Regex PersEn();

    /// <summary>Titre d'article tel que le thème le range (espaces, pas de « _ »).</summary>
    public static string TitreCle(string t) => t.Replace('_', ' ').Trim();

    public async Task Personne(string tmdb, bool forcer, CancellationToken annulation)
    {
        if (!forcer && Pret("pa1:" + tmdb))
        {
            return;
        }

        var pers = await Tmdb("person/" + tmdb, "fr-FR", null, "combined_credits,external_ids,images", null, annulation).ConfigureAwait(false);
        if (pers == null)
        {
            return;
        }

        var nomP = S(pers["name"]) ?? string.Empty;
        var qid = S(pers["external_ids"]?["wikidata_id"]);
        JsonNode? liens = null;
        if (qid != null)
        {
            liens = (await Wikidata(new[] { qid }, "sitelinks|claims", annulation).ConfigureAwait(false))?["entities"]?[qid];
        }

        var titreFr = S(liens?["sitelinks"]?["frwiki"]?["title"]);
        var titreEn = S(liens?["sitelinks"]?["enwiki"]?["title"]);

        // Résumé Wikipédia (comme le thème : par Wikidata, sinon par le nom, en écartant les homonymes)
        JsonObject? resume = null;
        var cherche = titreFr ?? nomP;
        if (cherche.Length > 0)
        {
            var x = await Json("https://fr.wikipedia.org/api/rest_v1/page/summary/" + P(cherche.Replace(' ', '_')), annulation).ConfigureAwait(false);
            var extrait = S(x?["extract"]);
            if (x != null && S(x["type"]) != "disambiguation" && !string.IsNullOrEmpty(extrait)
                && (titreFr != null || MetierFr().IsMatch(Norm(S(x["description"])) + " " + Norm(extrait.Length > 300 ? extrait[..300] : extrait))))
            {
                resume = new JsonObject
                {
                    ["title"] = S(x["title"]),
                    ["extract"] = extrait,
                    ["description"] = S(x["description"]),
                    ["type"] = S(x["type"]),
                    ["wikibase_item"] = S(x["wikibase_item"]),
                    ["thumbnail"] = S(x["thumbnail"]?["source"]) is { } th ? new JsonObject { ["source"] = th } : null
                };
            }
        }

        var titreArticle = S(resume?["title"]);
        if (titreArticle != null && !Pret("wp3:" + TitreCle(titreArticle)))
        {
            Garder("wp3:" + TitreCle(titreArticle), await FilmoWiki(TitreCle(titreArticle), annulation).ConfigureAwait(false));
        }

        // Biographie : celle de TMDB si elle est assez longue, sinon Wikipédia, sinon TMDB en anglais traduite
        JsonObject? bio = null;
        var bioTmdb = S(pers["biography"]) ?? string.Empty;
        if (bioTmdb.Length <= 250)
        {
            if (resume != null)
            {
                bio = new JsonObject { ["texte"] = S(resume["extract"]), ["source"] = "Wikipédia", ["lien"] = "https://fr.wikipedia.org/wiki/" + P((titreArticle ?? cherche).Replace(' ', '_')) };
            }
            else
            {
                var en = await Tmdb("person/" + tmdb, "en-US", null, null, null, annulation).ConfigureAwait(false);
                var b = S(en?["biography"]);
                var tr = !string.IsNullOrEmpty(b) ? (await Traduire(new List<string> { b }, annulation).ConfigureAwait(false))[0] : null;
                bio = tr != null ? new JsonObject { ["texte"] = tr, ["source"] = "TMDB (anglais), traduit" } : bioTmdb.Length > 0 ? new JsonObject { ["texte"] = bioTmdb, ["source"] = "TMDB" } : null;
            }
        }

        var lieu = S(pers["place_of_birth"]);
        string? lieuFr = lieu != null ? (await Traduire(new List<string> { lieu }, annulation).ConfigureAwait(false))[0] : null;

        // En bref (Wikidata) et « Le saviez-vous ? » (Wikipédia français, sinon anglais traduit)
        JsonObject? faits = null;
        if (liens != null)
        {
            var pays = Ids(liens, "P27", false).Take(3).ToList();
            var prix = Ids(liens, "P166", false);
            var taille = Valeurs(liens, "P2048", false).FirstOrDefault();
            var m = Montant(taille);
            double? cm = m.HasValue ? m.Value * ((S(taille!["unit"]) ?? string.Empty).EndsWith("Q11573", StringComparison.Ordinal) ? 100 : 1) : null;
            var tous = pays.Concat(prix.Take(4)).Distinct().ToList();
            var l = tous.Count > 0 ? await Wikidata(tous, "labels", annulation).ConfigureAwait(false) : null;
            string? NomL(string i) => S(l?["entities"]?[i]?["labels"]?["fr"]?["value"]);
            faits = new JsonObject
            {
                ["pays"] = new JsonArray(pays.Select(NomL).Where(x => x != null).Select(x => (JsonNode)JsonValue.Create(x!)).ToArray()),
                ["prix"] = prix.Count,
                ["prixNoms"] = new JsonArray(prix.Take(4).Select(NomL).Where(x => x != null).Distinct().Select(x => (JsonNode)JsonValue.Create(x!)).ToArray()),
                ["nominations"] = Valeurs(liens, "P1411", false).Count,
                ["taille"] = cm is > 100 and < 250 ? (int?)Math.Round(cm.Value) : null
            };
        }

        var titreExtras = titreArticle ?? titreFr;
        var anec = new JsonArray();
        var voixTextes = new JsonArray();
        if (titreExtras != null)
        {
            var racine = await PageWiki("fr", titreExtras, annulation).ConfigureAwait(false);
            if (racine != null)
            {
                racine.Retirer("style", "table", "figure", ".thumb", ".infobox", ".navbox", ".bandeau", ".mw-editsection", ".noprint", ".hatnote");
                var titres = new string?[8];
                string section = string.Empty;
                bool garde = false, voixSec = false;
                foreach (var n in racine.Elements.ToList())
                {
                    var tete = Titre(n, "h2", "h3", "h4");
                    if (tete != null)
                    {
                        var niv = tete.Nom[1] - '0';
                        titres[niv] = tete.TexteComplet().Trim();
                        for (var k = niv + 1; k < titres.Length; k++)
                        {
                            titres[k] = null;
                        }

                        section = titres[niv]!;
                        var ch = string.Join(" / ", titres.Where(t => !string.IsNullOrEmpty(t)).Select(Norm));
                        voixSec = PersVoix().IsMatch(ch);
                        garde = !voixSec && PersOk().IsMatch(ch) && !PersNon().IsMatch(ch);
                        continue;
                    }

                    var lot = n.Est("p") ? new List<Noeud> { n } : n.Est("ul") ? n.Elements.Where(e => e.Est("li")).ToList() : new List<Noeud>();
                    foreach (var m in lot)
                    {
                        var a = AReference(m);
                        var c = m.Copie();
                        c.Retirer("sup", ".reference");
                        var t = Propre(Crochets().Replace(c.TexteComplet(), string.Empty));
                        if (voixSec && n.Est("p") && t.Length > 30)
                        {
                            if (voixTextes.Count < 3)
                            {
                                voixTextes.Add(t);
                            }
                        }
                        else if (garde && a && t.Length > 80 && anec.Count < 14)
                        {
                            anec.Add(new JsonObject { ["texte"] = t, ["section"] = section, ["spoil"] = false, ["source"] = "Wikipédia", ["verifie"] = true });
                        }
                    }
                }
            }
        }

        if (anec.Count < 4 && titreEn != null)
        {
            var racine = await PageWiki("en", titreEn, annulation).ConfigureAwait(false);
            var l = new List<(string Texte, string Section)>();
            if (racine != null)
            {
                string section = string.Empty;
                var garde = false;
                foreach (var n in racine.Elements.ToList())
                {
                    var tete = Titre(n, "h2", "h3");
                    if (tete != null)
                    {
                        section = tete.TexteComplet().Trim();
                        garde = PersEn().IsMatch(Norm(section));
                        continue;
                    }

                    if (!garde || !n.Est("p") || !n.Descendants().Any(d => d.Est("sup.reference")))
                    {
                        continue;
                    }

                    var c = n.Copie();
                    c.Retirer("sup", ".reference");
                    var tx = Propre(Crochets().Replace(c.TexteComplet(), string.Empty));
                    if (tx.Length > 80)
                    {
                        l.Add((tx, section));
                    }
                }
            }

            l = l.Take(10 - anec.Count).ToList();
            var tr = await Traduire(l.Select(a => a.Texte).Concat(l.Select(a => a.Section)).ToList(), annulation).ConfigureAwait(false);
            for (var i = 0; i < l.Count; i++)
            {
                if (tr[i] != null)
                {
                    anec.Add(new JsonObject { ["texte"] = tr[i], ["section"] = tr[l.Count + i] ?? "Carrière", ["source"] = "Wikipédia (anglais), traduit", ["verifie"] = true });
                }
            }
        }

        Garder("pa1:" + tmdb, new JsonObject
        {
            ["resume"] = resume,
            ["bio"] = bio,
            ["lieu"] = lieuFr,
            ["faits"] = faits,
            ["w"] = new JsonObject { ["anec"] = anec, ["voix"] = voixTextes, ["titre"] = titreExtras }
        });
    }

    /* Article Wikipédia d'une personne : filmographie et rôles de doublage (comme lirePersonneWiki du thème) */

    private static string Categorie(string chaine)
    {
        if (Regex.IsMatch(chaine, "jeux? video|jeu video"))
        {
            return "Jeux vidéo";
        }

        if (Regex.IsMatch(chaine, "animation|anime|dessins? animes?|manga"))
        {
            return "Animation";
        }

        if (Regex.IsMatch(chaine, "serie|television|telefilm|feuilleton|emission"))
        {
            return "Séries et télé";
        }

        if (Regex.IsMatch(chaine, "film|cinema|long|court"))
        {
            return "Films";
        }

        return Regex.IsMatch(chaine, "livre|audio|radio|podcast") ? "Livres audio et radio" : "Autres";
    }

    private sealed record Contexte(int? An, string Acteur);

    private static JsonObject Entree(Noeud li, Contexte ctx)
    {
        var c = li.Copie();
        c.Retirer("ul", "ol", "sup", ".reference");
        var t = Propre(Crochets().Replace(c.TexteComplet(), string.Empty));
        var an = Regex.Match(t, @"^(\d{4})");
        if (!an.Success)
        {
            an = Regex.Match(t, @"\((\d{4})\)");
        }

        var i = c.Premier("i");
        var dans = Regex.Match(t, @"^(?:\d{4}\s*[:–-]\s*)?(.+?)\s+dans\s");
        var role = Regex.Match(t, @"\s:\s([^:]+)$");
        return new JsonObject
        {
            ["titre"] = i != null ? i.TexteComplet().Trim() : string.Empty,
            ["an"] = an.Success ? int.Parse(an.Groups[1].Value, CultureInfo.InvariantCulture) : ctx.An,
            ["texte"] = t,
            ["acteur"] = dans.Success ? dans.Groups[1].Value.Trim() : ctx.Acteur,
            ["role"] = role.Success && role.Groups[1].Value.Length < 90 ? Regex.Replace(role.Groups[1].Value, @"\s*\(.*\)$", string.Empty).Trim() : string.Empty
        };
    }

    private static void Parcourir(Noeud liste, Contexte ctx, List<JsonObject> sortie)
    {
        foreach (var li in liste.Elements.Where(e => e.Nom == "li"))
        {
            var e = Entree(li, ctx);
            var titre = S(e["titre"]) ?? string.Empty;
            if (titre.Length > 0)
            {
                sortie.Add(e);
            }

            var sous = li.Elements.FirstOrDefault(x => x.Nom is "ul" or "ol");
            if (sous != null)
            {
                var an = e["an"] is JsonValue av && av.TryGetValue<int>(out var ai) ? ai : ctx.An;
                var acteur = ctx.Acteur;
                if (titre.Length == 0)
                {
                    var m = Regex.Match(S(e["texte"]) ?? string.Empty, @"(.+?)\s+dans\s*:?$");
                    if (m.Success)
                    {
                        acteur = m.Groups[1].Value;
                    }
                }

                Parcourir(sous, new Contexte(an, acteur), sortie);
            }
        }
    }

    private async Task<JsonObject> FilmoWiki(string titre, CancellationToken annulation)
    {
        var filmo = new JsonArray();
        var voix = new JsonArray();
        var res = new JsonObject { ["titre"] = titre, ["filmo"] = filmo, ["voix"] = voix };
        var racine = await PageWiki("fr", titre, annulation).ConfigureAwait(false);
        if (racine == null)
        {
            return res;
        }

        racine.Retirer("style", "figure", ".thumb", ".infobox", ".navbox", ".bandeau", ".mw-editsection", ".noprint", ".hatnote");
        var titres = new string?[8];
        var chaine = string.Empty;
        foreach (var n in racine.Elements.ToList())
        {
            var tete = Titre(n, "h2", "h3", "h4", "h5");
            if (tete != null)
            {
                var niv = tete.Nom[1] - '0';
                titres[niv] = tete.TexteComplet().Trim();
                for (var k = niv + 1; k < titres.Length; k++)
                {
                    titres[k] = null;
                }

                chaine = string.Join(" / ", titres.Where(t => !string.IsNullOrEmpty(t)).Select(Norm));
                continue;
            }

            if (!n.Est("ul", "ol"))
            {
                continue;
            }

            var doublage = Regex.IsMatch(chaine, "doublage|voix") && !Regex.IsMatch(chaine, "voix francophones|voix francaises|voix quebecoises");
            var estFilmo = Regex.IsMatch(chaine, "filmographie|cinema|television|courts? metrages?|longs? metrages?|series");
            if (!doublage && !estFilmo)
            {
                continue;
            }

            var l = new List<JsonObject>();
            Parcourir(n, new Contexte(null, string.Empty), l);
            var cat = Categorie(chaine);
            foreach (var e in l)
            {
                e["cat"] = cat;
                var cible = doublage ? voix : filmo;
                if (cible.Count < (doublage ? 600 : 400))
                {
                    cible.Add(e);
                }
            }
        }

        return res;
    }
}
