using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.IO;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.WolfFlix.Services;

/// <summary>Où en est la modification d'un fichier.</summary>
public sealed class EtatModification
{
    public bool EnCours { get; set; }

    public string Id { get; set; } = string.Empty;

    public string Nom { get; set; } = string.Empty;

    public string Etape { get; set; } = string.Empty;

    public string Erreur { get; set; } = string.Empty;

    public DateTime? Fini { get; set; }
}

/// <summary>
/// Retire des pistes de sous-titres d'un fichier vidéo (et écrit la langue des pistes audio reconnues),
/// <b>sans réencoder</b> : ffmpeg recopie les images et le son tels quels dans un nouveau fichier
/// (une à quelques minutes), qui est vérifié avant de remplacer l'ancien. Même chemin : même identifiant Jellyfin.
/// </summary>
public sealed class ModificationFichiers
{
    private static readonly string[] ExtensionsSousTitres = { ".srt", ".ass", ".ssa", ".vtt", ".sub", ".idx", ".sup", ".smi" };

    private readonly IMediaSourceManager _sources;
    private readonly IMediaEncoder _encodeur;
    private readonly IProviderManager _fournisseurs;
    private readonly IFileSystem _fs;
    private readonly PistesAudio _audio;
    private readonly ILogger<ModificationFichiers> _log;
    private readonly SemaphoreSlim _verrou = new(1, 1);

    public ModificationFichiers(IMediaSourceManager sources, IMediaEncoder encodeur, IProviderManager fournisseurs, IFileSystem fs, PistesAudio audio, ILogger<ModificationFichiers> log)
    {
        _sources = sources;
        _encodeur = encodeur;
        _fournisseurs = fournisseurs;
        _fs = fs;
        _audio = audio;
        _log = log;
    }

    public EtatModification Etat { get; private set; } = new();

    /// <summary>Lance la modification en arrière-plan. Faux si une autre modification est en cours.</summary>
    public bool Lancer(BaseItem item, IReadOnlyCollection<int> retirer, bool ecrireLangues)
    {
        if (!_verrou.Wait(0))
        {
            return false;
        }

        Etat = new EtatModification { EnCours = true, Id = item.Id.ToString("N"), Nom = item.Name ?? string.Empty, Etape = "Préparation" };
        _ = Task.Run(async () =>
        {
            try
            {
                await Modifier(item, retirer, ecrireLangues).ConfigureAwait(false);
                Etat.Etape = "Terminé";
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "WolfFlix : modification de {Chemin} impossible", item.Path);
                Etat.Erreur = ex is UnauthorizedAccessException
                    ? "Jellyfin n'a pas le droit d'écrire dans le dossier de ce film (droits du dossier sur le serveur). Rien n'a été changé."
                    : ex.Message;
            }
            finally
            {
                Etat.EnCours = false;
                Etat.Fini = DateTime.UtcNow;
                _verrou.Release();
            }
        });
        return true;
    }

    private async Task Modifier(BaseItem item, IReadOnlyCollection<int> retirer, bool ecrireLangues)
    {
        var chemin = item.Path ?? string.Empty;
        if (!File.Exists(chemin))
        {
            throw new InvalidOperationException("Fichier introuvable : " + chemin);
        }

        var flux = _sources.GetMediaStreams(item.Id);

        // 1. Sous-titres dans un fichier à part (.srt…) : le fichier est simplement supprimé
        foreach (var s in flux.Where(x => x.IsExternal && x.Type == MediaStreamType.Subtitle && retirer.Contains(x.Index)))
        {
            if (!string.IsNullOrEmpty(s.Path) && File.Exists(s.Path) && ExtensionsSousTitres.Contains(Path.GetExtension(s.Path).ToLowerInvariant()))
            {
                File.Delete(s.Path);
                _log.LogInformation("WolfFlix : sous-titres supprimés : {Chemin}", s.Path);
            }
        }

        // 2. Pistes dans le fichier vidéo
        var internes = flux.Where(s => !s.IsExternal && s.Type == MediaStreamType.Subtitle && retirer.Contains(s.Index)).Select(s => s.Index).ToHashSet();
        var langues = new Dictionary<int, string>();
        var decisions = _audio.Decisions(item);
        if (ecrireLangues)
        {
            foreach (var a in _audio.Audios(item, flux).Where(x => !x.Externe && x.Langue.Length > 0 && x.Langue != "vo" && x.Source is "ecoute" or "manuel" or "nom" or "deduction" or "titre"))
            {
                var notee = PistesAudio.Normaliser(flux.First(s => s.Index == a.Index).Language);
                if (notee != a.Langue)
                {
                    langues[a.Index] = a.Langue;
                }
            }
        }

        if (internes.Count > 0 || langues.Count > 0)
        {
            await Remuxer(item, chemin, internes, langues).ConfigureAwait(false);

            // Les langues décidées suivent les pistes dans le nouveau fichier (numéros décalés)
            var nouvelles = new Dictionary<int, LangueDecidee>();
            foreach (var (i, d) in decisions)
            {
                if (!internes.Contains(i) && !langues.ContainsKey(i))
                {
                    nouvelles[i - internes.Count(x => x < i)] = d;
                }
            }

            _audio.Deplacer(chemin, nouvelles);
        }

        // 3. Jellyfin relit le fichier (pistes à jour)
        Etat.Etape = "Mise à jour de la fiche";
        _fournisseurs.QueueRefresh(item.Id, new MetadataRefreshOptions(new DirectoryService(_fs))
        {
            MetadataRefreshMode = MetadataRefreshMode.Default,
            ImageRefreshMode = MetadataRefreshMode.None,
            ForceSave = true,
            IsAutomated = false
        }, RefreshPriority.High);
    }

    private async Task Remuxer(BaseItem item, string chemin, HashSet<int> retirer, Dictionary<int, string> langues)
    {
        var ext = Path.GetExtension(chemin).ToLowerInvariant();
        if (ext is not (".mkv" or ".mp4" or ".m4v"))
        {
            throw new InvalidOperationException("Seuls les fichiers MKV et MP4 peuvent être modifiés (celui-ci est en " + ext.TrimStart('.').ToUpperInvariant() + ").");
        }

        var ffmpeg = _encodeur.EncoderPath;
        if (string.IsNullOrEmpty(ffmpeg) || string.IsNullOrEmpty(_encodeur.ProbePath))
        {
            throw new InvalidOperationException("ffmpeg de Jellyfin introuvable.");
        }

        // Vérifie que les numéros de pistes de Jellyfin sont bien ceux du fichier
        Etat.Etape = "Lecture du fichier";
        var avant = await Sonder(chemin).ConfigureAwait(false) ?? throw new InvalidOperationException("Impossible de lire le fichier avec ffprobe.");
        foreach (var i in retirer)
        {
            if (!avant.Types.TryGetValue(i, out var t) || t != "subtitle")
            {
                throw new InvalidOperationException("La piste n° " + i + " n'est pas une piste de sous-titres dans le fichier : rien n'a été changé. Actualise la fiche du film puis réessaie.");
            }
        }

        foreach (var i in langues.Keys)
        {
            if (!avant.Types.TryGetValue(i, out var t) || t != "audio")
            {
                langues.Remove(i);
            }
        }

        var info = new FileInfo(chemin);
        var dossier = info.DirectoryName ?? throw new InvalidOperationException("Dossier introuvable.");
        var libre = new DriveInfo(dossier).AvailableFreeSpace;
        if (libre < info.Length + 500_000_000)
        {
            throw new InvalidOperationException("Pas assez de place sur le disque pour faire la copie (" + (info.Length / 1e9).ToString("0.0", CultureInfo.GetCultureInfo("fr-FR")) + " Go nécessaires, il faut un peu plus).");
        }

        // Fichier caché (« . » au début) : Jellyfin ne le voit pas pendant la copie
        var tmp = Path.Combine(dossier, "." + Path.GetFileNameWithoutExtension(chemin) + ".wolfflix-tmp" + ext);
        var args = new List<string> { "-nostdin", "-v", "error", "-y", "-i", chemin, "-map", "0" };
        foreach (var i in retirer.OrderBy(x => x))
        {
            args.Add("-map");
            args.Add("-0:" + i.ToString(CultureInfo.InvariantCulture));
        }

        if (ext != ".mkv")
        {
            args.AddRange(new[] { "-map", "-0:d?" });
        }

        args.AddRange(new[] { "-c", "copy", "-map_metadata", "0", "-map_chapters", "0", "-max_muxing_queue_size", "9999" });
        foreach (var (i, code) in langues)
        {
            // Numéro de la piste dans le nouveau fichier (les pistes retirées avant elle décalent la numérotation)
            var sortie = i - retirer.Count(x => x < i);
            args.Add("-metadata:s:" + sortie.ToString(CultureInfo.InvariantCulture));
            args.Add("language=" + code);
        }

        args.AddRange(new[] { "-f", ext == ".mkv" ? "matroska" : "mp4", tmp });

        Etat.Etape = "Copie sans réencodage";
        try
        {
            var (code, erreurs) = await Lancer(ffmpeg, args, TimeSpan.FromHours(2)).ConfigureAwait(false);
            if (code != 0 || !File.Exists(tmp))
            {
                throw new InvalidOperationException("ffmpeg a échoué : " + Court(erreurs));
            }

            // Vérification avant de remplacer : même durée, bon nombre de pistes, taille cohérente
            Etat.Etape = "Vérification";
            var apres = await Sonder(tmp).ConfigureAwait(false) ?? throw new InvalidOperationException("La copie est illisible : rien n'a été changé.");
            var attendues = avant.Types.Count - retirer.Count - (ext != ".mkv" ? avant.Types.Values.Count(t => t == "data") : 0);
            if (apres.Types.Count != attendues)
            {
                throw new InvalidOperationException("La copie n'a pas le bon nombre de pistes (" + apres.Types.Count + " au lieu de " + attendues + ") : rien n'a été changé.");
            }

            if (avant.Duree > 0 && Math.Abs(apres.Duree - avant.Duree) > Math.Max(2, avant.Duree * 0.005))
            {
                throw new InvalidOperationException("La copie n'a pas la même durée : rien n'a été changé.");
            }

            var taille = new FileInfo(tmp).Length;
            if (taille < info.Length * 0.95)
            {
                throw new InvalidOperationException("La copie est trop petite : rien n'a été changé.");
            }

            // Mêmes droits que l'original (pour pouvoir encore le déplacer par le partage réseau)
            if (!OperatingSystem.IsWindows())
            {
                try
                {
                    File.SetUnixFileMode(tmp, File.GetUnixFileMode(chemin));
                }
                catch (Exception)
                {
                    // pas grave
                }
            }

            Etat.Etape = "Remplacement";
            File.Move(tmp, chemin, true);
            _log.LogInformation("WolfFlix : {Chemin} modifié sans réencodage ({Retirees} piste(s) retirée(s), {Langues} langue(s) écrite(s))", chemin, retirer.Count, langues.Count);
        }
        finally
        {
            try
            {
                if (File.Exists(tmp))
                {
                    File.Delete(tmp);
                }
            }
            catch (Exception)
            {
                // tant pis
            }
        }
    }

    private sealed class Sonde
    {
        public double Duree { get; set; }

        public Dictionary<int, string> Types { get; } = new();
    }

    private async Task<Sonde?> Sonder(string chemin)
    {
        var (code, sortie) = await Lancer(_encodeur.ProbePath, new[] { "-v", "error", "-show_entries", "format=duration:stream=index,codec_type", "-of", "json", chemin }, TimeSpan.FromMinutes(2), true).ConfigureAwait(false);
        if (code != 0)
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(sortie);
            var s = new Sonde();
            if (doc.RootElement.TryGetProperty("format", out var f) && f.TryGetProperty("duration", out var d)
                && double.TryParse(d.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var duree))
            {
                s.Duree = duree;
            }

            if (doc.RootElement.TryGetProperty("streams", out var st))
            {
                foreach (var x in st.EnumerateArray())
                {
                    s.Types[x.GetProperty("index").GetInt32()] = x.TryGetProperty("codec_type", out var t) ? t.GetString() ?? string.Empty : string.Empty;
                }
            }

            return s;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static async Task<(int Code, string Texte)> Lancer(string programme, IEnumerable<string> args, TimeSpan delai, bool sortie = false)
    {
        var psi = new ProcessStartInfo { FileName = programme, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        foreach (var a in args)
        {
            psi.ArgumentList.Add(a);
        }

        using var p = Process.Start(psi) ?? throw new InvalidOperationException("Impossible de lancer " + programme);
        using var limite = new CancellationTokenSource(delai);
        var lectureSortie = p.StandardOutput.ReadToEndAsync(limite.Token);
        var lectureErreurs = p.StandardError.ReadToEndAsync(limite.Token);
        try
        {
            await p.WaitForExitAsync(limite.Token).ConfigureAwait(false);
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

            return (-1, "délai dépassé");
        }

        var o = await lectureSortie.ConfigureAwait(false);
        var e = await lectureErreurs.ConfigureAwait(false);
        return (p.ExitCode, sortie ? o : e);
    }

    private static string Court(string t)
    {
        t = (t ?? string.Empty).Trim();
        return t.Length > 300 ? t[..300] + "…" : t;
    }
}
