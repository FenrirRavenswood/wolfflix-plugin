using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.WolfFlix.Services;

/// <summary>Langue décidée pour une piste audio dont le fichier ne dit rien (écoutée ou choisie à la main).</summary>
public sealed class LangueDecidee
{
    /// <summary>Code ISO 639-2 (« fre », « eng »…), ou « ? » si l'écoute n'a rien pu dire.</summary>
    public string Langue { get; set; } = string.Empty;

    /// <summary>« ecoute » (reconnue par WolfFlix) ou « manuel » (choisie par l'administrateur).</summary>
    public string Source { get; set; } = string.Empty;

    public double Confiance { get; set; }

    public DateTime Date { get; set; }
}

/// <summary>Langues décidées pour un fichier (oubliées si le fichier change).</summary>
public sealed class LanguesFichier
{
    public long Taille { get; set; }

    public DateTime Modifie { get; set; }

    public Dictionary<int, LangueDecidee> Audio { get; set; } = new();
}

/// <summary>Une piste, telle que la page Santé l'affiche.</summary>
public sealed class PisteInfo
{
    public int Index { get; set; }

    /// <summary>« Audio » ou « Subtitle ».</summary>
    public string Type { get; set; } = string.Empty;

    /// <summary>Code de langue (« fre », « eng »…), vide si inconnue.</summary>
    public string Langue { get; set; } = string.Empty;

    /// <summary>D'où vient la langue : fichier, titre, nom, ecoute, manuel, texte (sous-titres lus), deduction.</summary>
    public string Source { get; set; } = string.Empty;

    public string Titre { get; set; } = string.Empty;

    public string Codec { get; set; } = string.Empty;

    /// <summary>Sous-titres : « complet », « force », « sdh », ou « ? » (pas encore analysé).</summary>
    public string Classe { get; set; } = string.Empty;

    public int Repliques { get; set; }

    public bool Externe { get; set; }

    public int Canaux { get; set; }
}

/// <summary>Une piste audio à écouter (langue inconnue).</summary>
public sealed class PisteAEcouter
{
    public string Id { get; set; } = string.Empty;

    public string Nom { get; set; } = string.Empty;

    public int Index { get; set; }

    public double Duree { get; set; }

    public string Titre { get; set; } = string.Empty;

    public int Canaux { get; set; }
}

/// <summary>
/// Langue des pistes audio : celle écrite dans le fichier, sinon le titre de la piste, le nom du fichier,
/// une déduction (VO notée + une piste inconnue), ou ce que WolfFlix a entendu (écoute dans la page Santé).
/// </summary>
public sealed partial class PistesAudio
{
    private readonly ILibraryManager _bibliotheque;
    private readonly IMediaEncoder _encodeur;
    private readonly ILogger<PistesAudio> _log;
    private readonly object _ecriture = new();
    private ConcurrentDictionary<string, LanguesFichier>? _cache;

    public PistesAudio(ILibraryManager bibliotheque, IMediaEncoder encodeur, ILogger<PistesAudio> log)
    {
        _bibliotheque = bibliotheque;
        _encodeur = encodeur;
        _log = log;
    }

    [GeneratedRegex(@"\b(vff|vfq|vfi|vf2|vf|truefrench|french|fran[cç]ais|francais|qu[ée]b[ée]cois|version fran[cç]aise)\b", RegexOptions.IgnoreCase)]
    private static partial Regex TitreFrancais();

    [GeneratedRegex(@"\b(vo|vost|original|english|anglais|eng)\b", RegexOptions.IgnoreCase)]
    private static partial Regex TitreVo();

    [GeneratedRegex(@"\b(english|anglais)\b", RegexOptions.IgnoreCase)]
    private static partial Regex TitreAnglais();

    [GeneratedRegex(@"(^|[\W_])(truefrench|vff|vfq|vfi|vf2|french)([\W_]|$)", RegexOptions.IgnoreCase)]
    private static partial Regex NomFrancais();

    [GeneratedRegex(@"(^|[\W_])multi([\W_]|$)", RegexOptions.IgnoreCase)]
    private static partial Regex NomMulti();

    private static readonly Dictionary<string, string> Codes2 = new(StringComparer.OrdinalIgnoreCase)
    {
        ["fr"] = "fre", ["en"] = "eng", ["es"] = "spa", ["de"] = "ger", ["it"] = "ita", ["ja"] = "jpn", ["ko"] = "kor", ["zh"] = "chi",
        ["ru"] = "rus", ["pt"] = "por", ["nl"] = "dut", ["sv"] = "swe", ["da"] = "dan", ["no"] = "nor", ["fi"] = "fin", ["pl"] = "pol",
        ["tr"] = "tur", ["ar"] = "ara", ["hi"] = "hin", ["he"] = "heb", ["el"] = "gre", ["cs"] = "cze", ["hu"] = "hun", ["th"] = "tha",
        ["uk"] = "ukr", ["ro"] = "rum", ["id"] = "ind", ["vi"] = "vie", ["fa"] = "per", ["la"] = "lat"
    };

    private static readonly Dictionary<string, string> NomsLangues = new(StringComparer.OrdinalIgnoreCase)
    {
        ["fre"] = "français", ["vo"] = "VO (pas la VF)", ["eng"] = "anglais", ["spa"] = "espagnol", ["ger"] = "allemand", ["ita"] = "italien", ["jpn"] = "japonais",
        ["kor"] = "coréen", ["chi"] = "chinois", ["rus"] = "russe", ["por"] = "portugais", ["dut"] = "néerlandais", ["swe"] = "suédois",
        ["dan"] = "danois", ["nor"] = "norvégien", ["fin"] = "finnois", ["pol"] = "polonais", ["tur"] = "turc", ["ara"] = "arabe",
        ["hin"] = "hindi", ["heb"] = "hébreu", ["gre"] = "grec", ["cze"] = "tchèque", ["hun"] = "hongrois", ["tha"] = "thaï",
        ["ukr"] = "ukrainien", ["rum"] = "roumain", ["ind"] = "indonésien", ["vie"] = "vietnamien", ["per"] = "persan", ["lat"] = "latin"
    };

    private static string Chemin
    {
        get
        {
            var d = Plugin.Instance?.DataFolderPath ?? Path.Combine(Path.GetTempPath(), "wolfflix");
            Directory.CreateDirectory(d);
            return Path.Combine(d, "pistes-langues.json");
        }
    }

    private ConcurrentDictionary<string, LanguesFichier> Cache
    {
        get
        {
            if (_cache != null)
            {
                return _cache;
            }

            try
            {
                var d = File.Exists(Chemin) ? System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, LanguesFichier>>(File.ReadAllText(Chemin)) : null;
                _cache = new ConcurrentDictionary<string, LanguesFichier>(d ?? new Dictionary<string, LanguesFichier>());
            }
            catch (Exception)
            {
                _cache = new ConcurrentDictionary<string, LanguesFichier>();
            }

            return _cache;
        }
    }

    /// <summary>Code de langue sur 3 lettres (« fre »), ou vide si la langue n'est pas connue.</summary>
    public static string Normaliser(string? langue)
    {
        var l = (langue ?? string.Empty).Trim().ToLowerInvariant();
        if (l.Length == 0 || l is "und" or "unk" or "mis" or "zxx" or "mul" or "unknown" or "?")
        {
            return string.Empty;
        }

        if (l is "fra" or "fr" || l.StartsWith("fr-", StringComparison.Ordinal))
        {
            return "fre";
        }

        if (l is "deu")
        {
            return "ger";
        }

        if (l.Length == 2 || (l.Length == 5 && l[2] == '-'))
        {
            return Codes2.TryGetValue(l[..2], out var c) ? c : l[..2];
        }

        return l;
    }

    public static string NomLangue(string code) => NomsLangues.TryGetValue(code, out var n) ? n : code;

    public static bool TitreDitFrancais(string? titre) => !string.IsNullOrEmpty(titre) && TitreFrancais().IsMatch(titre);

    private static bool AJour(string chemin, LanguesFichier f)
    {
        try
        {
            var i = new FileInfo(chemin);
            return i.Exists && i.Length == f.Taille && i.LastWriteTimeUtc == f.Modifie;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>Langues décidées (écoute, choix manuel) encore valables pour ce fichier.</summary>
    public Dictionary<int, LangueDecidee> Decisions(BaseItem item)
    {
        if (string.IsNullOrEmpty(item.Path) || !Cache.TryGetValue(item.Path, out var f) || !AJour(item.Path, f))
        {
            return new Dictionary<int, LangueDecidee>();
        }

        return f.Audio;
    }

    /// <summary>Retient la langue d'une piste (langue vide = oublier).</summary>
    public void Retenir(BaseItem item, int index, string langue, string source, double confiance)
    {
        if (string.IsNullOrEmpty(item.Path) || !File.Exists(item.Path))
        {
            return;
        }

        var info = new FileInfo(item.Path);
        var f = Cache.AddOrUpdate(
            item.Path,
            _ => new LanguesFichier { Taille = info.Length, Modifie = info.LastWriteTimeUtc },
            (_, ancien) => AJour(item.Path, ancien) ? ancien : new LanguesFichier { Taille = info.Length, Modifie = info.LastWriteTimeUtc });
        lock (f)
        {
            if (string.IsNullOrEmpty(langue))
            {
                f.Audio.Remove(index);
            }
            else
            {
                var code = langue == "?" ? "?" : Normaliser(langue);
                f.Audio[index] = new LangueDecidee { Langue = code.Length > 0 ? code : "?", Source = source, Confiance = confiance, Date = DateTime.UtcNow };
            }
        }

        Sauver();
    }

    /// <summary>Après une modification du fichier (pistes retirées) : les décisions suivent le nouveau fichier.</summary>
    public void Deplacer(string chemin, Dictionary<int, LangueDecidee> decisions)
    {
        if (!File.Exists(chemin))
        {
            return;
        }

        var info = new FileInfo(chemin);
        Cache[chemin] = new LanguesFichier { Taille = info.Length, Modifie = info.LastWriteTimeUtc, Audio = decisions };
        Sauver();
    }

    /// <summary>Langue de chaque piste audio d'une vidéo, avec d'où elle vient.</summary>
    public List<PisteInfo> Audios(BaseItem item, IReadOnlyList<MediaStream> flux)
    {
        var decisions = Decisions(item);
        var res = new List<PisteInfo>();
        foreach (var a in flux.Where(x => x.Type == MediaStreamType.Audio))
        {
            var p = new PisteInfo
            {
                Index = a.Index,
                Type = "Audio",
                Titre = a.Title ?? string.Empty,
                Codec = (a.Codec ?? string.Empty).ToUpperInvariant(),
                Externe = a.IsExternal,
                Canaux = a.Channels ?? 0
            };
            var titre = a.Title ?? string.Empty;
            var code = Normaliser(a.Language);
            if (TitreFrancais().IsMatch(titre) && code != "fre")
            {
                // Le titre dit VFF / VFQ / Français : on le croit, même si la langue notée est fausse ou absente
                p.Langue = "fre";
                p.Source = "titre";
            }
            else if (code.Length > 0)
            {
                p.Langue = code;
                p.Source = "fichier";
            }
            else if (decisions.TryGetValue(a.Index, out var d) && d.Langue != "?")
            {
                p.Langue = d.Langue;
                p.Source = d.Source;
            }
            else if (TitreAnglais().IsMatch(titre))
            {
                p.Langue = "eng";
                p.Source = "titre";
            }

            res.Add(p);
        }

        // Déductions pour les pistes encore inconnues
        var inconnues = res.Where(p => p.Langue.Length == 0).ToList();
        if (inconnues.Count == 1 && !res.Any(p => p.Langue == "fre"))
        {
            var nom = Path.GetFileNameWithoutExtension(item.Path ?? string.Empty);
            var autres = res.Where(p => p != inconnues[0]).ToList();
            if (NomFrancais().IsMatch(nom))
            {
                inconnues[0].Langue = "fre";
                inconnues[0].Source = "nom";
            }
            else if (autres.Count > 0 && autres.All(p => p.Langue.Length > 0 && p.Langue != "fre") && (NomMulti().IsMatch(nom) || autres.Any(p => TitreVo().IsMatch(p.Titre))))
            {
                // « MULTi » ou une VO bien notée + une seule piste sans langue : c'est la VF
                inconnues[0].Langue = "fre";
                inconnues[0].Source = "deduction";
            }
        }

        return res;
    }

    /// <summary>Pistes audio sans langue connue, dans les films qui n'ont pas de VF sûre (à faire écouter par la page Santé).</summary>
    public List<PisteAEcouter> AEcouter(bool refaire)
    {
        var res = new List<PisteAEcouter>();
        var films = _bibliotheque.GetItemList(new InternalItemsQuery { IncludeItemTypes = new[] { BaseItemKind.Movie }, Recursive = true, IsVirtualItem = false });
        foreach (var f in films.OfType<Movie>())
        {
            IReadOnlyList<MediaStream> flux;
            try
            {
                flux = f.GetMediaStreams();
            }
            catch (Exception)
            {
                continue;
            }

            var audios = Audios(f, flux);
            if (audios.Any(a => a.Langue == "fre"))
            {
                continue;
            }

            var decisions = Decisions(f);
            foreach (var a in audios.Where(x => x.Langue.Length == 0 && !x.Externe))
            {
                // Une piste déjà écoutée sans résultat n'est pas réécoutée, sauf si on le demande
                if (!refaire && decisions.ContainsKey(a.Index))
                {
                    continue;
                }

                res.Add(new PisteAEcouter
                {
                    Id = f.Id.ToString("N"),
                    Nom = f.Name ?? string.Empty,
                    Index = a.Index,
                    Duree = (f.RunTimeTicks ?? 0) / (double)TimeSpan.TicksPerSecond,
                    Titre = a.Titre,
                    Canaux = a.Canaux
                });
            }
        }

        return res.OrderBy(x => x.Nom, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    /// <summary>
    /// Extrait 30 secondes d'une piste audio, en 16 kHz mono (WAV), pour l'écoute dans le navigateur.
    /// En 5.1 / 7.1, seul le canal central est gardé : c'est là que sont les dialogues.
    /// </summary>
    public async Task<byte[]?> Echantillon(BaseItem item, int index, double debut, CancellationToken annulation)
    {
        var chemin = item.Path;
        var ffmpeg = _encodeur.EncoderPath;
        if (string.IsNullOrEmpty(chemin) || !File.Exists(chemin) || string.IsNullOrEmpty(ffmpeg))
        {
            return null;
        }

        var piste = item.GetMediaStreams().FirstOrDefault(s => s.Index == index && s.Type == MediaStreamType.Audio && !s.IsExternal);
        if (piste == null)
        {
            return null;
        }

        var psi = new ProcessStartInfo { FileName = ffmpeg, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        var args = new List<string>
        {
            "-nostdin", "-v", "error", "-ss", Math.Max(0, debut).ToString("0.###", CultureInfo.InvariantCulture), "-i", chemin,
            "-map", "0:" + index.ToString(CultureInfo.InvariantCulture), "-t", "30", "-vn", "-sn", "-dn"
        };
        if ((piste.Channels ?? 0) >= 5)
        {
            args.AddRange(new[] { "-af", "pan=mono|c0=c2" });
        }
        else
        {
            args.AddRange(new[] { "-ac", "1" });
        }

        args.AddRange(new[] { "-ar", "16000", "-c:a", "pcm_s16le", "-f", "wav", "pipe:1" });
        foreach (var a in args)
        {
            psi.ArgumentList.Add(a);
        }

        using var p = Process.Start(psi);
        if (p == null)
        {
            return null;
        }

        using var limite = CancellationTokenSource.CreateLinkedTokenSource(annulation);
        limite.CancelAfter(TimeSpan.FromSeconds(60));
        try
        {
            using var ms = new MemoryStream();
            var erreurs = p.StandardError.ReadToEndAsync(limite.Token);
            await p.StandardOutput.BaseStream.CopyToAsync(ms, limite.Token).ConfigureAwait(false);
            await p.WaitForExitAsync(limite.Token).ConfigureAwait(false);
            if (ms.Length < 1000)
            {
                _log.LogDebug("WolfFlix : extrait audio vide pour {Nom} : {Erreurs}", item.Name, await erreurs.ConfigureAwait(false));
                return null;
            }

            // ffmpeg écrit une taille inconnue dans l'en-tête quand il sort dans un tube : on la corrige
            var b = ms.ToArray();
            CorrigerEntete(b);
            return b;
        }
        catch (OperationCanceledException)
        {
            try
            {
                p.Kill(true);
            }
            catch (Exception)
            {
                // déjà terminé
            }

            return null;
        }
    }

    private static void CorrigerEntete(byte[] b)
    {
        if (b.Length < 44 || b[0] != 'R' || b[1] != 'I' || b[2] != 'F' || b[3] != 'F')
        {
            return;
        }

        BitConverter.TryWriteBytes(new Span<byte>(b, 4, 4), b.Length - 8);
        int p = 12;
        while (p + 8 <= b.Length)
        {
            var id = System.Text.Encoding.ASCII.GetString(b, p, 4);
            var taille = BitConverter.ToInt32(b, p + 4);
            if (id == "data")
            {
                BitConverter.TryWriteBytes(new Span<byte>(b, p + 4, 4), b.Length - p - 8);
                return;
            }

            if (taille < 0 || p + 8 + taille > b.Length)
            {
                return;
            }

            p += 8 + taille + (taille % 2);
        }
    }

    private void Sauver()
    {
        lock (_ecriture)
        {
            try
            {
                var tmp = Chemin + ".tmp";
                File.WriteAllText(tmp, System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, LanguesFichier>(Cache)));
                File.Move(tmp, Chemin, true);
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "WolfFlix : impossible d'enregistrer les langues des pistes");
            }
        }
    }
}
