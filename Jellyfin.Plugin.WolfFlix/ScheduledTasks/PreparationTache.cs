using Jellyfin.Plugin.WolfFlix.Services;
using MediaBrowser.Model.Tasks;

namespace Jellyfin.Plugin.WolfFlix.ScheduledTasks;

/// <summary>Tâche planifiée : toutes les fiches (films, séries, acteurs) préparées à l'avance, chaque nuit.</summary>
public class PreparationTache : IScheduledTask
{
    private readonly Preparation _preparation;

    public PreparationTache(Preparation preparation)
    {
        _preparation = preparation;
    }

    public string Name => "Préparer les fiches";

    public string Key => "WolfFlixPreparerFiches";

    public string Description => "Rassemble à l'avance tout ce qu'affichent les fiches (infos, anecdotes, voix françaises, photos, rôles, fiches des acteurs) pour qu'elles s'ouvrent tout de suite. Le premier passage peut durer plusieurs heures ; ensuite, seules les fiches de plus de 20 jours et les nouveautés sont refaites.";

    public string Category => "WolfFlix";

    public Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
        => _preparation.ToutPreparer(progress, cancellationToken);

    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
    {
        return new[]
        {
            new TaskTriggerInfo { Type = TaskTriggerInfoType.DailyTrigger, TimeOfDayTicks = TimeSpan.FromHours(3).Ticks }
        };
    }
}
