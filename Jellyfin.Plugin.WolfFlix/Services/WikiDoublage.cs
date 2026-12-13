using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.WolfFlix.Services;

/// <summary>
/// Voix françaises (France) depuis le « Wiki Doublage francophone » (wikidoublage.fandom.com, gratuit) :
/// on cherche les pages de comédiens qui citent à la fois l'acteur et le film, puis on vérifie dans la
/// « voxographie » que le film est bien rangé sous cet acteur. Les pages de comédiens québécois sont écartées.
/// Résultats gardés 30 jours en mémoire.
/// </summary>
public sealed partial class WikiDoublage
{
    private const string Api = "https://wikidoublage.fandom.com/fr/api.php";
    private readonly IHttpClientFactory _http;
    private readonly ILogger<WikiDoublage> _log;
    private readonly ConcurrentDictionary<string, (DateTime Quand, string? Comedien)> _cache = new();
    private readonly SemaphoreSlim _verrou = new(6, 6);

    private readonly Fiches _fiches;

    public WikiDoublage(IHttpClientFactory http, Fiches fiches, ILogger<WikiDoublage> log)
    {
        _http = http;
        _fiches = fiches;
        _log = log;
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex Espaces();

    [GeneratedRegex(@"\s*\([^)]*\)\s*$")]
    private static partial Regex Parentheses();

    public static string Norm(string s)
    {
        var d = (s ?? string.Empty).Normalize(NormalizationForm.FormD);
        var b = new StringBuilder();
        foreach (var c in d)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark)
            {
                continue;
            }

            b.Append(char.IsLetterOrDigit(c) ? char.ToLowerInvariant(c) : ' ');
        }

        return Espaces().Replace(b.ToString(), " ").Trim();
    }

    private async Task<JsonDocument?> Lire(string url, CancellationToken annulation)
    {
        await _verrou.WaitAsync(annulation).ConfigureAwait(false);
        try
        {
            using var client = _http.CreateClient();
            client.Timeout = TimeSpan.FromSeconds(8);
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("User-Agent", "WolfFlix-Jellyfin/0.15 (extension Jellyfin personnelle)");
            using var r = await client.SendAsync(req, annulation).ConfigureAwait(false);
            return r.IsSuccessStatusCode ? JsonDocument.Parse(await r.Content.ReadAsStringAsync(annulation).ConfigureAwait(false)) : null;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            _log.LogDebug(e, "WolfFlix : Wiki Doublage injoignable");
            return null;
        }
        finally
        {
            _verrou.Release();
        }
    }

    /// <summary>Comédien français qui double <paramref name="acteur"/> dans l'un des <paramref name="titres"/>, ou null.</summary>
    public async Task<string?> Trouver(string acteur, IReadOnlyList<string> titres, int? annee, CancellationToken annulation)
    {
        var cle = Norm(acteur) + "|" + string.Join("|", titres.Select(Norm)) + "|" + annee;
        if (_cache.TryGetValue(cle, out var c) && DateTime.UtcNow - c.Quand < TimeSpan.FromDays(30))
        {
            return c.Comedien;
        }

        // Gardé aussi sur le disque : une voix trouvée (ou pas) ne se recherche plus après un redémarrage
        var disque = _fiches.LireMemo("wikidoublage|" + cle, TimeSpan.FromDays(30));
        if (disque != null)
        {
            try
            {
                var v = JsonSerializer.Deserialize<string?>(disque);
                _cache[cle] = (DateTime.UtcNow, v);
                return v;
            }
            catch (JsonException)
            {
                // on refait la recherche
            }
        }

        string? trouve = null;
        var vues = new HashSet<string>();
        foreach (var titre in titres.Where(t => !string.IsNullOrWhiteSpace(t)).Distinct().Take(3))
        {
            // D'abord la recherche exacte (« acteur » « titre »), puis une recherche plus souple
            foreach (var q in new[] { "\"" + acteur + "\" \"" + titre + "\"", acteur + " " + titre })
            {
            using var doc = await Lire(Api + "?action=query&list=search&srlimit=8&srwhat=text&format=json&srsearch=" + Uri.EscapeDataString(q), annulation).ConfigureAwait(false);
            if (doc == null || !doc.RootElement.TryGetProperty("query", out var qq) || !qq.TryGetProperty("search", out var res))
            {
                continue;
            }

            foreach (var r in res.EnumerateArray().Take(4))
            {
                var page = r.GetProperty("title").GetString() ?? string.Empty;
                if (page.Length == 0 || !vues.Add(page) || page.Contains(':', StringComparison.Ordinal))
                {
                    continue;
                }

                if (await Verifier(page, acteur, titre, annee, annulation).ConfigureAwait(false))
                {
                    trouve = Parentheses().Replace(page, string.Empty);
                    break;
                }
            }

            if (trouve != null)
            {
                break;
            }
            }

            if (trouve != null)
            {
                break;
            }
        }

        if (_cache.Count > 20000)
        {
            _cache.Clear();
        }

        _cache[cle] = (DateTime.UtcNow, trouve);
        _fiches.EcrireMemo("wikidoublage|" + cle, JsonSerializer.Serialize(trouve));
        return trouve;
    }

    /// <summary>La page du comédien range-t-elle ce film sous cet acteur (et est-ce un comédien de France) ?</summary>
    private async Task<bool> Verifier(string page, string acteur, string titre, int? annee, CancellationToken annulation)
    {
        using var doc = await Lire(Api + "?action=parse&prop=wikitext&format=json&page=" + Uri.EscapeDataString(page), annulation).ConfigureAwait(false);
        if (doc == null || !doc.RootElement.TryGetProperty("parse", out var p) || !p.TryGetProperty("wikitext", out var w))
        {
            return false;
        }

        var texte = w.ValueKind == JsonValueKind.Object ? w.GetProperty("*").GetString() ?? string.Empty : w.GetString() ?? string.Empty;
        var debut = Norm(texte.Length > 1500 ? texte[..1500] : texte);
        if (debut.Contains("quebec", StringComparison.Ordinal) || debut.Contains("quebecois", StringComparison.Ordinal))
        {
            return false;   // comédien du Québec (VQ), pas la VF de France
        }

        var nActeur = Norm(acteur);
        var nTitre = Norm(titre);
        var contexte = string.Empty;
        foreach (var brut in texte.Split('\n'))
        {
            var ligne = Norm(brut);
            if (ligne.Length == 0)
            {
                continue;
            }

            // « * Chris Pratt <WP> … dans : » ouvre la liste des films où ce comédien double Chris Pratt
            if (ligne.EndsWith(" dans", StringComparison.Ordinal) || brut.TrimEnd().EndsWith("dans :", StringComparison.Ordinal) || brut.TrimEnd().EndsWith("dans:", StringComparison.Ordinal))
            {
                contexte = ligne;
                continue;
            }

            if (brut.StartsWith("=", StringComparison.Ordinal))
            {
                contexte = string.Empty;
                continue;
            }

            if (!(" " + ligne + " ").Contains(" " + nTitre + " ", StringComparison.Ordinal))
            {
                continue;
            }

            var bonActeur = ligne.Contains(nActeur, StringComparison.Ordinal) || contexte.Contains(nActeur, StringComparison.Ordinal);
            var bonneAnnee = annee == null || !Regex.IsMatch(ligne, @"\b(19|20)\d{2}\b")
                || Enumerable.Range(annee.Value - 1, 3).Any(a => ligne.Contains(a.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal));
            if (bonActeur && bonneAnnee)
            {
                return true;
            }
        }

        return false;
    }
}
