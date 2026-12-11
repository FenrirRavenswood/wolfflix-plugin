using Jellyfin.Plugin.WolfFlix.Services;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaSegments;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.WolfFlix.ScheduledTasks;

/// <summary>Tâche planifiée : trouve les intros et les génériques de fin des séries (empreinte audio).</summary>
public class GeneriquesTache : IScheduledTask
{
    private readonly Generiques _generiques;
    private readonly IMediaSegmentManager _segments;
    private readonly ILibraryManager _bibliotheque;
    private readonly ILogger<GeneriquesTache> _log;

    public GeneriquesTache(Generiques generiques, IMediaSegmentManager segments, ILibraryManager bibliotheque, ILogger<GeneriquesTache> log)
    {
        _generiques = generiques;
        _segments = segments;
        _bibliotheque = bibliotheque;
        _log = log;
    }

    public string Name => "Intros et génériques des séries";

    public string Key => "WolfFlixGeneriques";

    public string Description => "Écoute le début et la fin des épisodes de chaque saison pour trouver la musique d'ouverture et le générique de fin, et les donne au lecteur (« Passer l'intro », « Passer le générique »). S'arrête au bout de 4 h ; la nuit suivante reprend où elle s'est arrêtée.";

    public string Category => "WolfFlix";

    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        var faits = await _generiques.ToutAnalyser(progress, TimeSpan.FromHours(4), cancellationToken).ConfigureAwait(false);
        foreach (var item in faits)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await _segments.RunSegmentPluginProviders(item, _bibliotheque.GetLibraryOptions(item), false, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                _log.LogDebug(e, "WolfFlix : segments non enregistrés pour {Nom}", item.Name);
            }
        }
    }

    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
    {
        return new[]
        {
            new TaskTriggerInfo { Type = TaskTriggerInfoType.DailyTrigger, TimeOfDayTicks = TimeSpan.FromHours(3).Ticks }
        };
    }
}
