using System.Collections.Concurrent;
using System.Net;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.WolfFlix.Services;

/// <summary>Une anecdote (titre + texte), en français.</summary>
public sealed class Anecdote
{
    public string Titre { get; set; } = string.Empty;

    public string Texte { get; set; } = string.Empty;
}

/// <summary>
/// « Secrets de tournage » d'AlloCiné (en français, écrits par la rédaction d'AlloCiné).
/// L'identifiant AlloCiné vient de Wikidata (P1265 film, P1267 série), fourni par le thème.
/// Gardés 14 jours en mémoire.
/// </summary>
public sealed partial class Allocine
{
    private readonly IHttpClientFactory _http;
    private readonly ILogger<Allocine> _log;
    private readonly ConcurrentDictionary<string, (DateTime Quand, List<Anecdote> Liste)> _cache = new();

    public Allocine(IHttpClientFactory http, ILogger<Allocine> log)
    {
        _http = http;
        _log = log;
    }

    [GeneratedRegex(@"<(script|style|noscript|svg|footer|nav)\b.*?</\1>", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex Bruit();

    [GeneratedRegex(@"<h2\b[^>]*>(?<t>.*?)</h2>(?<c>.*?)(?=<h2\b|$)", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex Blocs();

    /// <summary>Ce qui suit la dernière anecdote sur la page (autres films, bandes-annonces, actus) : coupé.</summary>
    [GeneratedRegex(@"\s*(Les secrets de tournage des films|Secrets de tournage des films|Trailers des films|Bandes?-annonces des films|Toutes les actus|Back to Top|Actus Tournages|Voir (tous )?les secrets|Les films les plus populaires|Prochainement au cin[ée]ma|Newsletter|Suivez-nous).*$", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex Queue();

    [GeneratedRegex(@"<[^>]+>")]
    private static partial Regex Balises();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Espaces();

    [GeneratedRegex(@"synopsis|regarder|derni[eè]res? news|acteurs et actrices|infos? techniques?|si vous aimez|casting complet|[ée]quipe technique|photos|vod|blu-?ray|dvd|o[uù] voir|s[ée]ances|^avis|spectateurs|presse|secrets? de tournage|[àa] l'affiche|derniers?|r[ée]cents?|autres films|du m[êe]me|plus populaires|films? les plus|s[ée]ries? les plus|vid[ée]os?|newsletter|bandes?-annonces?|commentaires?|prochainement|meilleurs|^top\b|^voir|^lire|^suivez|^les films|^les s[ée]ries|acteurs?$|casting|critiques?|^news|^article|publicit|^\d+ secrets?", RegexOptions.IgnoreCase)]
    private static partial Regex TitreGenerique();

    private static string Texte(string html)
    {
        var t = Balises().Replace(html.Replace("<br", " <br", StringComparison.OrdinalIgnoreCase).Replace("</p>", " </p>", StringComparison.OrdinalIgnoreCase), " ");
        t = WebUtility.HtmlDecode(t);
        return Espaces().Replace(t, " ").Trim();
    }

    public async Task<List<Anecdote>> Secrets(long id, bool serie, CancellationToken annulation)
    {
        var cle = (serie ? "s" : "f") + id;
        if (_cache.TryGetValue(cle, out var c) && DateTime.UtcNow - c.Quand < TimeSpan.FromDays(14))
        {
            return c.Liste;
        }

        var url = serie
            ? "https://www.allocine.fr/series/ficheserie-" + id + "/secrets-tournage/"
            : "https://www.allocine.fr/film/fichefilm-" + id + "/secrets-tournage/";
        var liste = new List<Anecdote>();
        try
        {
            using var client = _http.CreateClient();
            client.Timeout = TimeSpan.FromSeconds(15);
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0 Safari/537.36");
            req.Headers.TryAddWithoutValidation("Accept-Language", "fr-FR,fr;q=0.9");
            using var r = await client.SendAsync(req, annulation).ConfigureAwait(false);
            // Film sans secrets de tournage : AlloCiné renvoie vers la fiche du film (synopsis, VOD, news…) : rien à garder
            var finale = r.RequestMessage?.RequestUri?.AbsolutePath ?? string.Empty;
            if (r.IsSuccessStatusCode && finale.Contains("secrets-tournage", StringComparison.OrdinalIgnoreCase))
            {
                var html = Bruit().Replace(await r.Content.ReadAsStringAsync(annulation).ConfigureAwait(false), " ");
                foreach (Match m in Blocs().Matches(html))
                {
                    var titre = Texte(m.Groups["t"].Value);
                    var texte = Queue().Replace(Texte(m.Groups["c"].Value).Replace("Publicité", string.Empty, StringComparison.Ordinal), string.Empty).Trim();
                    // Une anecdote AlloCiné tient en quelques phrases : un bloc énorme a avalé le reste de la page
                    if (texte.Length > 1500)
                    {
                        continue;
                    }
                    if (TitreGenerique().IsMatch(titre))
                    {
                        // Après les secrets du film viennent ceux d'autres films (« à l'affiche »…) : on s'arrête là
                        if (liste.Count > 0)
                        {
                            break;
                        }

                        continue;
                    }

                    if (titre.Length < 3 || titre.Length > 120 || texte.Length < 40 || texte.Length > 3000)
                    {
                        continue;
                    }

                    liste.Add(new Anecdote { Titre = titre, Texte = texte });
                    if (liste.Count >= 40)
                    {
                        break;
                    }
                }
            }
            else
            {
                _log.LogDebug("WolfFlix : AlloCiné a répondu {Code} pour {Url}", (int)r.StatusCode, url);
            }
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            _log.LogDebug(e, "WolfFlix : AlloCiné injoignable pour {Url}", url);
        }

        if (_cache.Count > 2000)
        {
            _cache.Clear();
        }

        _cache[cle] = (DateTime.UtcNow, liste);
        return liste;
    }
}
