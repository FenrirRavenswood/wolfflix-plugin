using Jellyfin.Plugin.WolfFlix.Services;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Tasks;

namespace Jellyfin.Plugin.WolfFlix.ScheduledTasks;

/// <summary>Tâche planifiée : remet dans leurs sagas et cycles les titres que Jellyfin en a sortis.</summary>
public class GardienTache : IScheduledTask
{
    private readonly GardienCollections _gardien;

    public GardienTache(GardienCollections gardien)
    {
        _gardien = gardien;
    }

    public string Name => "Gardien des sagas et cycles";

    public string Key => "WolfFlixGardien";

    public string Description => "Remet dans leurs collections les films, séries, saisons et épisodes que Jellyfin en a sortis (fichier réencodé, renommé ou déplacé, saison recréée), et garde l'ordre WolfFlix. Passe aussi après chaque analyse de la médiathèque.";

    public string Category => "WolfFlix";

    public Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
        => _gardien.Verifier(cancellationToken);

    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
    {
        return new[]
        {
            new TaskTriggerInfo { Type = TaskTriggerInfoType.IntervalTrigger, IntervalTicks = TimeSpan.FromHours(6).Ticks }
        };
    }
}

/// <summary>Après chaque analyse de la médiathèque.</summary>
public class GardienApresAnalyse : ILibraryPostScanTask
{
    private readonly GardienCollections _gardien;

    public GardienApresAnalyse(GardienCollections gardien)
    {
        _gardien = gardien;
    }

    public Task Run(IProgress<double> progress, CancellationToken cancellationToken)
        => _gardien.Verifier(cancellationToken);
}
