using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.WolfFlix.Services;

/// <summary>
/// Traduction en français des textes trouvés en anglais (anecdotes, biographies, mots-clés).
/// Service gratuit sans clé (traducteur web de Google, repli MyMemory) ; chaque traduction est gardée
/// sur le serveur (traductions.json) pour ne jamais la redemander.
/// </summary>
public sealed class Traduction
{
    private readonly IHttpClientFactory _http;
    private readonly ILogger<Traduction> _log;
    private readonly ConcurrentDictionary<string, string> _cache = new();
    private readonly SemaphoreSlim _verrou = new(2, 2);
    private bool _charge;
    private int _modifs;

    public Traduction(IHttpClientFactory http, ILogger<Traduction> log)
    {
        _http = http;
        _log = log;
    }

    private static string Chemin
    {
        get
        {
            var d = Plugin.Instance?.DataFolderPath ?? Path.Combine(Path.GetTempPath(), "wolfflix");
            Directory.CreateDirectory(d);
            return Path.Combine(d, "traductions.json");
        }
    }

    private static string Cle(string texte)
        => Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(texte))).Substring(0, 24);

    private void Charger()
    {
        if (_charge)
        {
            return;
        }

        _charge = true;
        try
        {
            if (File.Exists(Chemin))
            {
                var d = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(Chemin));
                if (d != null)
                {
                    foreach (var kv in d)
                    {
                        _cache[kv.Key] = kv.Value;
                    }
                }
            }
        }
        catch (Exception e)
        {
            _log.LogWarning(e, "WolfFlix : traductions illisibles, on repart de zéro");
        }
    }

    private void Enregistrer()
    {
        try
        {
            // Pas plus de 20 000 traductions gardées
            var d = _cache.Count > 20000 ? _cache.Take(15000).ToDictionary(k => k.Key, k => k.Value) : new Dictionary<string, string>(_cache);
            var tmp = Chemin + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(d));
            File.Move(tmp, Chemin, true);
        }
        catch (Exception e)
        {
            _log.LogWarning(e, "WolfFlix : impossible d'enregistrer les traductions");
        }
    }

    /// <summary>Traduit chaque texte en français (le texte d'origine est rendu s'il n'a pas pu être traduit).</summary>
    public async Task<string[]> Traduire(IReadOnlyList<string> textes, CancellationToken annulation)
    {
        Charger();
        var sortie = new string[textes.Count];
        var taches = new List<Task>();
        for (var i = 0; i < textes.Count; i++)
        {
            var t = (textes[i] ?? string.Empty).Trim();
            if (t.Length == 0 || t.Length > 5000)
            {
                sortie[i] = t;
                continue;
            }

            if (_cache.TryGetValue(Cle(t), out var deja))
            {
                sortie[i] = deja;
                continue;
            }

            var n = i;
            taches.Add(Task.Run(
                async () =>
                {
                    await _verrou.WaitAsync(annulation).ConfigureAwait(false);
                    try
                    {
                        var r = await Google(t, annulation).ConfigureAwait(false) ?? await MyMemory(t, annulation).ConfigureAwait(false);
                        sortie[n] = r ?? t;
                        if (r != null)
                        {
                            _cache[Cle(t)] = r;
                            Interlocked.Increment(ref _modifs);
                        }
                    }
                    finally
                    {
                        _verrou.Release();
                    }
                },
                annulation));
        }

        await Task.WhenAll(taches).ConfigureAwait(false);
        if (Interlocked.Exchange(ref _modifs, 0) > 0)
        {
            Enregistrer();
        }

        return sortie;
    }

    private async Task<string?> Google(string texte, CancellationToken annulation)
    {
        try
        {
            using var client = _http.CreateClient();
            client.Timeout = TimeSpan.FromSeconds(15);
            using var corps = new FormUrlEncodedContent(new Dictionary<string, string> { ["q"] = texte });
            using var r = await client.PostAsync("https://translate.googleapis.com/translate_a/single?client=gtx&sl=auto&tl=fr&dt=t", corps, annulation).ConfigureAwait(false);
            if (!r.IsSuccessStatusCode)
            {
                return null;
            }

            using var doc = JsonDocument.Parse(await r.Content.ReadAsStringAsync(annulation).ConfigureAwait(false));
            var b = new StringBuilder();
            foreach (var morceau in doc.RootElement[0].EnumerateArray())
            {
                if (morceau.ValueKind == JsonValueKind.Array && morceau.GetArrayLength() > 0 && morceau[0].ValueKind == JsonValueKind.String)
                {
                    b.Append(morceau[0].GetString());
                }
            }

            var s = b.ToString().Trim();
            return s.Length > 0 ? s : null;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            _log.LogDebug(e, "WolfFlix : traduction Google impossible");
            return null;
        }
    }

    private async Task<string?> MyMemory(string texte, CancellationToken annulation)
    {
        if (texte.Length > 480)
        {
            return null;
        }

        try
        {
            using var client = _http.CreateClient();
            client.Timeout = TimeSpan.FromSeconds(15);
            var url = "https://api.mymemory.translated.net/get?langpair=en|fr&q=" + Uri.EscapeDataString(texte);
            using var doc = JsonDocument.Parse(await client.GetStringAsync(url, annulation).ConfigureAwait(false));
            var s = doc.RootElement.GetProperty("responseData").GetProperty("translatedText").GetString();
            return string.IsNullOrWhiteSpace(s) || s.Contains("MYMEMORY WARNING", StringComparison.Ordinal) ? null : s;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            _log.LogDebug(e, "WolfFlix : traduction MyMemory impossible");
            return null;
        }
    }
}
