using CommunityToolkit.Mvvm.Input;
using PathwayDevTool.Models;
using PathwayDevTool.Services.Processes;
using PathwayDevTool.Services.Ui;

namespace PathwayDevTool.ViewModels;

public partial class MainViewModel
{
    #region Collection / Group Management

    [RelayCommand(CanExecute = nameof(CanRunCollection))]
    private async Task RunCollectionAsync()
    {
        // Every service this run is going to start. They all show Cancel from the first moment (queued), and
        // whatever happens, none of them may stay queued once the run is over.
        List<Microservice> queued = [];
        void ReleaseQueue()
        {
            foreach (var s in queued) s.IsQueued = false;
        }

        try
        {
            if (CollectionServices.Count == 0) throw new Exception("No services in collection");

            var toStart = CollectionServices.Where(s => !s.IsRunning && !s.IsStarting && !s.IsQueued).ToList();
            if (toStart.Count == 0)
            {
                await _dialog.ShowMessageAsync("All services in collection are already running, starting or queued.", "Collection Status");
                return;
            }

            // Queue everything now, before the first await, so every button turns into Cancel at once instead of
            // only the ones whose group has started. Cancel on a queued service removes it from this run.
            foreach (var s in toStart) s.IsQueued = true;
            queued = toStart;

            var (gateway, necessary, regular, comm) = SplitStartStages(toStart);

            // Failures are collected and reported once; a dialog per service would stall the groups behind it.
            var failures = new List<(string Name, string Reason)>();

            async Task StartGroupAsync(IReadOnlyList<Microservice> group)
            {
                // A service the user cancelled while it waited is no longer queued and stays out of this run.
                var active = group.Where(s => s.IsQueued).ToList();
                if (active.Count == 0) return;

                var starts = new List<Task<StartResult>>(active.Count);
                foreach (var s in active)
                {
                    // Leaving the queue and starting happen in the same synchronous step: RunServiceAsync sets
                    // IsStarting before its first await, so the button never flashes back to Run in between.
                    s.IsQueued = false;
                    starts.Add(StartServiceAsync(s));
                }

                var results = await Task.WhenAll(starts);
                for (int i = 0; i < active.Count; i++)
                {
                    if (!results[i].Success && !results[i].Cancelled)
                        failures.Add((active[i].Name ?? "?", results[i].Reason ?? "Failed to start."));
                }
            }

            if (gateway != null) await StartGroupAsync([gateway]);
            if (necessary.Count > 0) await StartGroupAsync(necessary);
            if (regular.Count > 0) await StartGroupAsync(regular);
            if (comm.Count > 0) await StartGroupAsync(comm);

            RefreshViews();

            if (failures.Count > 0)
            {
                // Only the first line of each reason: the full text (with the last output) is in the service console.
                var lines = failures.Select(f => $"• {f.Name}: {f.Reason.Split('\n')[0]}");
                await _dialog.ShowMessageAsync(
                    $"{failures.Count} service(s) failed to start:\n\n{string.Join('\n', lines)}\n\nOpen the console of a service to see its last output.",
                    "Collection Start Warning", MessageIcon.Warning);
            }
        }
        catch (Exception ex)
        {
            ReleaseQueue();
            await _dialog.ShowMessageAsync($"Error: {ex.Message}", "Run Collection Error", MessageIcon.Error);
        }
        finally
        {
            ReleaseQueue();
            NotifyRunCommandsChanged();
        }
    }

    private bool CanRunCollection() => CollectionServices.Any(s => !s.IsRunning && !s.IsStarting && !s.IsQueued);

    [RelayCommand]
    private async Task AddServiceToGroupAsync(Microservice? service)
    {
        if (service == null || CollectionServices.Contains(service)) return;
        CollectionServices.Add(service);
        service.IsInCollection = true;
        await SaveGroupAsync();
        RunCollectionCommand.NotifyCanExecuteChanged();
        RefreshViews();
    }

    [RelayCommand]
    private async Task RemoveServiceFromGroupAsync(Microservice? service)
    {
        if (service == null) return;
        CollectionServices.Remove(service);
        service.IsInCollection = false;
        await SaveGroupAsync();
        RunCollectionCommand.NotifyCanExecuteChanged();
        RefreshViews();
    }

    [RelayCommand]
    private async Task ToggleCollectionAsync(Microservice? service)
    {
        if (service == null) return;
        if (service.IsInCollection)
            await RemoveServiceFromGroupAsync(service);
        else
            await AddServiceToGroupAsync(service);
    }

    private async Task SaveGroupAsync()
        => await _settings.SaveGroupAsync(CollectionServices.Select(s => s.Name ?? ""));

    private void LoadGroup(List<Microservice> necessaryServices)
    {
        var savedNames = _settings.LoadGroup();
        var orderedNames = necessaryServices.Select(s => s.Name)
            .Concat(savedNames).Distinct().ToList();

        CollectionServices.Clear();
        foreach (var name in orderedNames)
        {
            var svc = Services.FirstOrDefault(s => s.Name == name);
            if (svc != null) { CollectionServices.Add(svc); svc.IsInCollection = true; }
        }

        RunCollectionCommand.NotifyCanExecuteChanged();
    }

    #endregion

    private enum ServiceType { Web, Api, Gateway, SignalR }

    private static ServiceType CheckType(Microservice service) => service.Name switch
    {
        var n when n?.Contains("Web", StringComparison.OrdinalIgnoreCase) == true => ServiceType.Web,
        var n when n?.Contains("Ocelot", StringComparison.OrdinalIgnoreCase) == true => ServiceType.Gateway,
        var n when n?.Contains("SignalR", StringComparison.OrdinalIgnoreCase) == true => ServiceType.SignalR,
        _ => ServiceType.Api
    };

    private static readonly HashSet<string> NecessaryServiceKeywords = ["Identity", "Locations", "Notifications"];
    private static readonly HashSet<string> CommunicationKeywords = ["Chat", "Messaging", "SignalR"];

    /// <summary>
    /// Group label for the pill on a service card: Gateway, Core (the services every run needs), Realtime (SignalR) or
    /// Service. Display only. Chat and Messaging are labelled Service although <see cref="RunCollectionAsync"/> still starts
    /// them with the last group (<see cref="CommunicationKeywords"/>).
    /// </summary>
    private static string GetStartGroupText(string? name)
    {
        if (name?.Contains("OcelotApiGw", StringComparison.OrdinalIgnoreCase) == true) return "Gateway";
        if (NecessaryServiceKeywords.Any(k => name?.Contains(k, StringComparison.OrdinalIgnoreCase) == true)) return "Core";
        if (name?.Contains("SignalR", StringComparison.OrdinalIgnoreCase) == true) return "Realtime";
        return "Service";
    }

    /// <summary>
    /// The start stages of a collection run, in order: the gateway (the first OcelotApiGw), the necessary services
    /// (<see cref="NecessaryServiceKeywords"/>), the regular services, and last the communication services
    /// (<see cref="CommunicationKeywords"/>). <see cref="RunCollectionAsync"/> starts the stages one after the other and the
    /// services of a stage in parallel.
    /// </summary>
    private static (Microservice? Gateway, List<Microservice> Necessary, List<Microservice> Regular, List<Microservice> Communication)
        SplitStartStages(IReadOnlyList<Microservice> services)
    {
        var gateway = services.FirstOrDefault(s => s.Name?.Contains("OcelotApiGw", StringComparison.OrdinalIgnoreCase) == true);
        var necessary = services.Where(s => s != gateway && NecessaryServiceKeywords.Any(k => s.Name?.Contains(k, StringComparison.OrdinalIgnoreCase) == true)).ToList();
        var others = services.Except(necessary).Where(s => s != gateway).ToList();
        var comm = others.Where(s => CommunicationKeywords.Any(k => s.Name?.Contains(k, StringComparison.OrdinalIgnoreCase) == true)).ToList();
        var regular = others.Except(comm).ToList();
        return (gateway, necessary, regular, comm);
    }

    private static List<Microservice> GetNecessaryServices(List<Microservice> services) =>
        [.. services.Where(s => NecessaryServiceKeywords.Any(k => s.Name?.Contains(k, StringComparison.OrdinalIgnoreCase) == true))];
}
