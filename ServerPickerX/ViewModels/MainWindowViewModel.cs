using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MsBox.Avalonia.Enums;
using ServerPickerX.Comparers;
using ServerPickerX.Extensions;
using ServerPickerX.Models;
using ServerPickerX.Services.DependencyInjection;
using ServerPickerX.Services.Localizations;
using ServerPickerX.Services.Loggers;
using ServerPickerX.Services.MessageBoxes;
using ServerPickerX.Services.Pings;
using ServerPickerX.Services.Players;
using ServerPickerX.Services.Servers;
using ServerPickerX.Services.SystemFirewalls;
using ServerPickerX.Settings;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace ServerPickerX.ViewModels
{
    public partial class MainWindowViewModel : ViewModelBase
    {
        public ObservableCollectionExtended<ServerModel> ServerModels { get; set; } = [];

        // Search filter and sort, recomputed when the search text or sort changes
        public ObservableCollectionExtended<ServerModel> FilteredServerModels
        {
            get
            {
                IEnumerable<ServerModel> serverModels = ServerModels;

                if (!string.IsNullOrWhiteSpace(SearchText))
                {
                    serverModels = serverModels.Where(serverModel =>
                        serverModel.Name.Contains(SearchText, StringComparison.OrdinalIgnoreCase) ||
                        serverModel.Description.Contains(SearchText, StringComparison.OrdinalIgnoreCase));
                }

                return new ObservableCollectionExtended<ServerModel>(SortServerModels(serverModels));
            }
        }

        public ObservableCollectionExtended<PresetModel> PresetItems { get; set; } = [];

        public ServerModel? SelectedDataGridServerModel { get; set; }

        // Mvvm tool kit will auto generate source code to make this property observable
        // When updating a data binding property, reference by its auto property name (PascalCase)
        [ObservableProperty]
        public bool showProgressBar = false;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(FilteredServerModels))]
        public string searchText = string.Empty;

        [ObservableProperty]
        public bool serversLoaded = false;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(IsOperationAllowed))]
        [NotifyPropertyChangedFor(nameof(CanSelectPresets))]
        public bool serverModelsInitialized = false;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(IsOperationAllowed))]
        [NotifyPropertyChangedFor(nameof(CanSelectPresets))]
        public bool pendingOperation = false;

        [ObservableProperty]
        public PresetModel? selectedPreset;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(CanSelectPresets))]
        public bool hasPresets = false;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(FilteredServerModels))]
        public ServerSortField sortField = ServerSortField.Location;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(FilteredServerModels))]
        public bool sortDescending = false;

        // How many people are playing the selected game right now, worldwide. Empty until
        // Steam answers, and the view model is rebuilt for each game so it never carries over
        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(HasPlayerCount))]
        public string playerCount = string.Empty;

        public bool HasPlayerCount => !string.IsNullOrEmpty(PlayerCount);

        // Dependent/Computed prop for main UI buttons `IsEnabled` state
        public bool IsOperationAllowed => !PendingOperation && ServerModelsInitialized;

        public bool CanSelectPresets => IsOperationAllowed && HasPresets;

        public int BlockedServerCount => ServerModels.Count(serverModel => serverModel.IsBlocked);

        // Sort fallbacks so servers that have not answered land last
        private const int UnknownPing = 99999;

        private const int UnknownPacketLoss = 100;

        // How many servers a firewall error names before it speaks generally instead
        private const int MaxFailedServersNamed = 6;

        private readonly ILoggerService _loggerService;
        private readonly IMessageBoxService _messageBoxService;
        private readonly ILocalizationService _localizationService;
        private readonly IServerDataService _serverDataService;
        private readonly ISystemFirewallService _systemFirewallService;
        private readonly JsonSetting _jsonSetting;
        private readonly IPlayerCountService? _playerCountService;
        private readonly IPingService _pingService;

        // Parameterless constructor, allows design previewer to instantiate this class since it doesn't support DI
        public MainWindowViewModel()
        {
            _loggerService = ServiceLocator.GetRequiredService<ILoggerService>();
            _messageBoxService = ServiceLocator.GetRequiredService<IMessageBoxService>();
            _localizationService = ServiceLocator.GetRequiredService<ILocalizationService>();
            _serverDataService = ServiceLocator.GetRequiredService<IServerDataService>();
            _systemFirewallService = ServiceLocator.GetRequiredService<ISystemFirewallService>();
            _jsonSetting = ServiceLocator.GetRequiredService<JsonSetting>();
            _playerCountService = ServiceLocator.GetService<IPlayerCountService>();
            _pingService = ServiceLocator.GetService<IPingService>() ?? new SystemPingService();
        }

        // DI constructor, allows inversion of control and unit tests mocking
        public MainWindowViewModel(
            ILoggerService loggerService,
            IMessageBoxService messageBoxService,
            ILocalizationService localizationService,
            IServerDataService serverDataService,
            ISystemFirewallService systemFirewallService,
            JsonSetting jsonSetting,
            IPlayerCountService? playerCountService = null,
            IPingService? pingService = null
            )
        {
            _loggerService = loggerService;
            _messageBoxService = messageBoxService;
            _localizationService = localizationService;
            _serverDataService = serverDataService;
            _systemFirewallService = systemFirewallService;
            _jsonSetting = jsonSetting;
            _playerCountService = playerCountService;
            _pingService = pingService ?? new SystemPingService();
        }

        // On Linux this sends every ping through one shared socket, see IcmpSocketPingService
        public IPingService PingService => _pingService;

        public async Task LoadServersAsync()
        {
            ServersLoaded = await _serverDataService.LoadServersAsync();

            if (!ServersLoaded) return;

            await SetClusterStateAsync(_jsonSetting.is_clustered, false);

            ServerModelsInitialized = true;
        }

        [RelayCommand]
        public async Task ClusterUnclusterServersAsync()
        {
            await SetClusterStateAsync(!_jsonSetting.is_clustered, true);
        }

        public async Task SetClusterStateAsync(bool isClustered, bool shouldUnblockCurrentServers)
        {
            if (!ServersLoaded)
            {
                return;
            }

            bool clusterStateChanged = _jsonSetting.is_clustered != isClustered;

            // After initial load, clear the full current view before switching representations
            // so clustered/unclustered transitions do not carry stale rules forward
            if (shouldUnblockCurrentServers && ServerModelsInitialized && ServerModels.Count > 0)
            {
                bool unblocked = await PerformOperationAsync(false, ServerModels, false);

                if (!unblocked)
                {
                    return;
                }
            }

            if (clusterStateChanged)
            {
                _jsonSetting.is_clustered = isClustered;

                await _jsonSetting.SaveSettingsAsync();

                // Both views key servers differently and the rules were just cleared
                await _jsonSetting.SetBlockedServerKeysByGameModeAsync([]);

                await ClearLastSelectedPresetByGameModeAsync();
            }

            ServerData serverData = _serverDataService.GetServerData();
            List<ServerModel> serverModels = _jsonSetting.is_clustered
                ? serverData.ClusteredServers
                : serverData.UnclusteredServers;

            ServerModels.Clear();
            ServerModels.AddRange(serverModels);

            ApplyStoredBlockedState();

            // Before the firewall is read: on Linux that read is where the password window
            // comes up, and the cards show their last pings while it is open
            ApplyStoredReadings();

            await ReconcileBlockedStateAsync();

            OnPropertyChanged(nameof(FilteredServerModels));
            OnPropertyChanged(nameof(BlockedServerCount));

            _ = PingServersAsync(serverModels);
        }

        public PresetModel? GetCurrentGamePreset(string presetName)
        {
            return _jsonSetting.GetPresetByGameMode(_jsonSetting.game_mode, presetName);
        }

        public void LoadPresetPickerItems()
        {
            string? selectedPresetName = SelectedPreset?.Name;
            List<PresetModel> presetItems = _jsonSetting.GetPresetsByGameMode(_jsonSetting.game_mode);

            PresetItems.Clear();

            if (presetItems.Count == 0)
            {
                HasPresets = false;
                ClearSelectedPreset();
                return;
            }

            HasPresets = true;
            PresetItems.AddRange(presetItems);

            if (!string.IsNullOrWhiteSpace(selectedPresetName))
            {
                SelectPresetByName(selectedPresetName);
                return;
            }

            ClearSelectedPreset();
        }

        public void SelectPresetByName(string presetName)
        {
            SelectedPreset = PresetItems.FirstOrDefault(preset =>
                preset.Name.Equals(presetName, StringComparison.OrdinalIgnoreCase));
        }

        public string GetCurrentGameMode() => _jsonSetting.game_mode;

        public IReadOnlyList<ServerModel> GetCurrentGameServerModels(bool isClustered)
        {
            ServerData serverData = _serverDataService.GetServerData();

            return isClustered
                ? serverData.ClusteredServers
                : serverData.UnclusteredServers;
        }

        public async Task DeletePresetAsync(PresetModel preset)
        {
            string deletedPresetName = preset.Name;

            await _jsonSetting.RemovePresetAsync(_jsonSetting.game_mode, deletedPresetName);

            if (_jsonSetting.GetLastSelectedPresetNameByGameMode().Equals(deletedPresetName, StringComparison.OrdinalIgnoreCase))
            {
                await _jsonSetting.ClearLastSelectedPresetNameByGameModeAsync();
            }

            LoadPresetPickerItems();

            if (SelectedPreset?.Equals(preset) == true)
            {
                ClearSelectedPreset();
            }
        }

        public async Task<bool> ApplyPresetAsync(PresetModel preset)
        {
            if (!ServersLoaded)
            {
                return false;
            }

            if (!preset.GameMode.Equals(_jsonSetting.game_mode, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            bool presetApplied = await ApplyPresetWithResetAsync(preset);

            if (!presetApplied)
            {
                return false;
            }

            SelectPresetByName(preset.Name);

            await _jsonSetting.SetLastSelectedPresetNameByGameModeAsync(preset.Name);

            return true;
        }

        // Asks Steam once. Called when the window opens or the user refreshes, never on a timer
        public async Task RefreshPlayerCountAsync(string appId)
        {
            if (_playerCountService == null)
            {
                return;
            }

            int? playerCount = await _playerCountService.GetCurrentPlayerCountAsync(appId);

            // A failed check keeps the last number instead of making it flicker away
            if (playerCount == null)
            {
                return;
            }

            PlayerCount = playerCount.Value.ToString("N0", CultureInfo.CurrentCulture);
        }

        [RelayCommand]
        public void PingServers(ICollection<ServerModel> serverModels) => _ = PingServersAsync(serverModels);

        /// <param name="saveReadings">
        /// False right after a block or unblock, which has just written the
        /// settings file itself. The readings are still kept, they simply
        /// go to disk with the next write instead of costing one of their
        /// own, so one click is one write rather than two.
        /// </param>
        public async Task PingServersAsync(ICollection<ServerModel> serverModels, bool saveReadings = true)
        {
            if (serverModels.Count == 0)
            {
                return;
            }

            try
            {
                // A blocked server drops every probe, so probing it costs four
                // timeouts and destroys the reading taken before it was blocked
                List<Task> probes = serverModels
                    .Where(serverModel => !serverModel.IsBlocked)
                    .Select(serverModel => serverModel.PingServerAsync(_pingService))
                    .ToList();

                if (probes.Count == 0)
                {
                    return;
                }

                await Task.WhenAll(probes);
            }
            catch (InvalidOperationException)
            {
                // when user suddenly tries to cluster or uncluster the servers while server models are being iterated
            }
            catch (Exception ex)
            {
                // One unreachable relay must not take the whole sweep down with it
                await _loggerService.LogWarningAsync("A ping sweep did not finish cleanly: " + ex.Message);
            }

            if (saveReadings)
            {
                await PersistServerReadingsAsync();
            }
            else
            {
                _jsonSetting.SetServerReadingsByGameMode(CollectServerReadings());
            }
        }

        public void PingSelectedServer()
        {
            if (SelectedDataGridServerModel == null)
            {
                return;
            }

            SelectedDataGridServerModel.PingServer(_pingService);
        }

        // Flips one server between blocked and allowed, called by a card click
        public async Task<bool> ToggleServerBlockAsync(ServerModel? serverModel)
        {
            if (serverModel == null || !IsOperationAllowed)
            {
                return false;
            }

            ObservableCollection<ServerModel> serverModels = new() { serverModel };

            return await PerformOperationAsync(!serverModel.IsBlocked, serverModels);
        }

        // Blocks every server whose ping is at least as high as the one right clicked,
        // so a threshold can be set from a card instead of a number field in the toolbar
        public async Task<bool> BlockSlowerThanAsync(ServerModel? referenceServerModel)
        {
            if (referenceServerModel == null || !IsOperationAllowed)
            {
                return false;
            }

            int threshold = ParseMetric(referenceServerModel.Ping, UnknownPing);

            if (threshold == UnknownPing)
            {
                return false;
            }

            ObservableCollection<ServerModel> serverModels = new(
                ServerModels.Where(serverModel =>
                    !serverModel.IsBlocked
                    && ParseMetric(serverModel.Ping, UnknownPing) >= threshold
                    && ParseMetric(serverModel.Ping, UnknownPing) != UnknownPing)
                );

            if (serverModels.Count == 0)
            {
                return false;
            }

            return await PerformOperationAsync(true, serverModels);
        }

        /// Blocks what the wall is showing, which is everything when the
        /// search box is empty and only the matches when it is not.
        ///
        /// Searching and then pressing this is the only way to block a group
        /// of servers at once, so it deliberately follows the search rather
        /// than ignoring it. `UnblockVisibleAsync` is its opposite number and
        /// follows the search the same way, so the pair always act on the
        /// same servers.
        [RelayCommand]
        public async Task<bool> BlockAllAsync()
        {
            ObservableCollection<ServerModel> shown = FilteredServerModels;

            // Checked on what will actually be blocked. It used to look at
            // the whole list, so a search matching nothing still sent an
            // empty pass to the firewall
            if (shown.Count == 0)
            {
                return false;
            }

            return await PerformOperationAsync(true, shown);
        }

        /// Unblocks what the wall is showing. The button's other half.
        ///
        /// Separate from `UnblockAllAsync` on purpose: that one is what the
        /// app itself calls to clear every rule before switching game, after
        /// Valve changes the server list, and on the way out, and none of
        /// those may be narrowed by whatever happens to be typed in the
        /// search box.
        [RelayCommand]
        public async Task<bool> UnblockVisibleAsync()
        {
            ObservableCollection<ServerModel> shown = FilteredServerModels;

            if (shown.Count == 0)
            {
                return false;
            }

            return await PerformOperationAsync(false, shown);
        }

        [RelayCommand]
        public async Task<bool> BlockSelectedAsync(IList selectedServers)
        {
            if (selectedServers.Count == 0)
            {
                await _messageBoxService.ShowMessageBoxAsync(
                    _localizationService.GetLocaleValue("MessageBoxInfoTitle"),
                    _localizationService.GetLocaleValue("SelectOneServerToBlockDialogue")
                    );

                return false;
            }

            var serverModels = new ObservableCollection<ServerModel>(selectedServers.Cast<ServerModel>());

            return await PerformOperationAsync(true, serverModels);
        }

        [RelayCommand]
        public async Task<bool> UnblockAllAsync(bool? shouldClearLastSelectedPreset = true)
        {
            if (ServerModels == null || ServerModels.Count == 0)
            {
                return false;
            }

            return await PerformOperationAsync(false, ServerModels, shouldClearLastSelectedPreset ?? true);
        }

        [RelayCommand]
        public async Task<bool> UnblockSelectedAsync(IList selectedServers)
        {
            if (selectedServers.Count == 0)
            {
                await _messageBoxService.ShowMessageBoxAsync(
                    _localizationService.GetLocaleValue("MessageBoxInfoTitle"),
                    _localizationService.GetLocaleValue("SelectOneServerToUnblockDialogue")
                    );

                return false;
            }

            var serverModels = new ObservableCollection<ServerModel>(selectedServers.Cast<ServerModel>());

            return await PerformOperationAsync(false, serverModels);
        }

        public async Task<bool> PerformOperationAsync(
            bool shouldBlock,
            ObservableCollection<ServerModel> serverModels,
            bool shouldClearLastSelectedPreset = true
            )
        {
            if (PendingOperation)
            {
                await _messageBoxService.ShowMessageBoxAsync(
                    _localizationService.GetLocaleValue("MessageBoxInfoTitle"),
                    _localizationService.GetLocaleValue("PendingOperationDialogue"),
                    Icon.Setting
                    );

                return false;
            }

            // Prevent executing another operation while there is pending task,
            // else a task cancellation token can be implemented if needed
            PendingOperation = true;
            ShowProgressBar = true;

            try
            {
                IReadOnlyList<ServerModel> failedServers = [];

                try
                {
                    if (shouldBlock)
                    {
                        await _systemFirewallService.BlockServersAsync(serverModels);
                    }
                    else
                    {
                        await _systemFirewallService.UnblockServersAsync(serverModels);
                    }
                }
                catch (FirewallOperationException ex)
                {
                    // Some servers went through and some did not. Every server is
                    // shown as it really is, rather than the whole pass being
                    // marked as done or as not done
                    failedServers = ex.FailedServers;
                }

                ObservableCollection<ServerModel> changedServers = failedServers.Count == 0
                    ? serverModels
                    : new ObservableCollection<ServerModel>(
                        serverModels.Where(serverModel => !failedServers.Contains(serverModel))
                        );

                foreach (ServerModel serverModel in changedServers)
                {
                    serverModel.IsBlocked = shouldBlock;
                }

                // A server that failed shows what the message below says about it.
                // An unblock can only fail on a rule that is there, so that server
                // is blocked, even when its card said otherwise before
                foreach (ServerModel serverModel in failedServers)
                {
                    serverModel.IsBlocked = !shouldBlock;
                }

                await PersistBlockedServerKeysAsync();

                OnPropertyChanged(nameof(BlockedServerCount));

                // A pass where nothing went through leaves the blocks, and so the
                // preset they came from, exactly as they were
                if (shouldClearLastSelectedPreset && changedServers.Count > 0)
                {
                    await ClearLastSelectedPresetByGameModeAsync();
                }

                // Ping servers (parallel/fire-forget operation). The settings
                // file was written a few lines up, so the readings this sweep
                // produces are kept in memory and go out with the next write
                _ = PingServersAsync(changedServers, false);

                if (failedServers.Count == 0)
                {
                    await _loggerService.LogInfoAsync(shouldBlock
                        ? "Servers blocked successfully"
                        : "Servers unblocked successfully");

                    return true;
                }

                await ShowFirewallFailureAsync(shouldBlock, failedServers);

                return false;
            }
            catch (FirewallAccessException ex)
            {
                // Linux only: no rights to change the firewall, so nothing was changed and
                // every card is still right. Asking again happens on the next try
                await _loggerService.LogWarningAsync("The firewall was not changed: " + ex.Message);

                await ShowFirewallAccessNoticeAsync(ex);

                return false;
            }
            catch (Exception ex)
            {
                await _loggerService.LogErrorAsync("An error has occurred while blocking or unblocking servers.", ex.Message);

                await _messageBoxService.ShowMessageBoxAsync(
                    _localizationService.GetLocaleValue("MessageBoxErrorTitle"),
                    _localizationService.GetLocaleValue("FirewallErrorDialogue"),
                    Icon.Error
                    );

                return false;
            }
            finally
            {
                PendingOperation = false;
                ShowProgressBar = false;
            }
        }

        // Said out loud, never only written to the log: a server the user believes
        // is blocked, and is not, is the whole thing going wrong. A few names say
        // exactly what happened. A long list is one cause behind it all, a missing
        // permission say, so past a handful the message stays general and the log
        // names every server
        public async Task ShowFirewallFailureAsync(bool shouldBlock, IReadOnlyList<ServerModel> failedServers)
        {
            string message = failedServers.Count <= MaxFailedServersNamed
                ? string.Format(
                    _localizationService.GetLocaleValue(shouldBlock ? "BlockFailedDialogue" : "UnblockFailedDialogue"),
                    string.Join(", ", failedServers.Select(serverModel => serverModel.Description))
                    )
                : _localizationService.GetLocaleValue("FirewallErrorDialogue");

            await _messageBoxService.ShowMessageBoxAsync(
                _localizationService.GetLocaleValue("MessageBoxErrorTitle"),
                message,
                Icon.Error
                );
        }

        // Linux only, nothing was changed. A closed password window was the person's own
        // choice, so that is said as information. A window that could not be shown at all
        // is an error, and the log says why
        public async Task ShowFirewallAccessNoticeAsync(FirewallAccessException ex)
        {
            if (ex.PasswordWindowClosed)
            {
                await _messageBoxService.ShowMessageBoxAsync(
                    _localizationService.GetLocaleValue("MessageBoxInfoTitle"),
                    _localizationService.GetLocaleValue("FirewallAccessDialogue"),
                    Icon.Info
                    );

                return;
            }

            await _messageBoxService.ShowMessageBoxAsync(
                _localizationService.GetLocaleValue("MessageBoxErrorTitle"),
                _localizationService.GetLocaleValue("FirewallErrorDialogue"),
                Icon.Error
                );
        }

        public IServerDataService GetServerDataService()
        {
            return _serverDataService;
        }

        // Presets from older versions learn today's server list once, see PresetModel.KnownServerKeys
        public async Task InitializePresetServerListsAsync()
        {
            if (!ServersLoaded)
            {
                return;
            }

            ServerData serverData = _serverDataService.GetServerData();

            await _jsonSetting.InitializeKnownServerKeysByGameModeAsync(
                _jsonSetting.game_mode,
                serverData.ClusteredServers.Select(serverModel => serverModel.Description).ToList(),
                serverData.UnclusteredServers.Select(serverModel => serverModel.Name).ToList()
                );
        }

        private IEnumerable<ServerModel> SortServerModels(IEnumerable<ServerModel> serverModels)
        {
            return SortField switch
            {
                ServerSortField.Ping => SortDescending
                    ? serverModels.OrderByDescending(serverModel => ParseMetric(serverModel.Ping, UnknownPing))
                    : serverModels.OrderBy(serverModel => ParseMetric(serverModel.Ping, UnknownPing)),
                ServerSortField.PacketLoss => SortDescending
                    ? serverModels.OrderByDescending(serverModel => ParseMetric(serverModel.PacketLoss, UnknownPacketLoss))
                    : serverModels.OrderBy(serverModel => ParseMetric(serverModel.PacketLoss, UnknownPacketLoss)),
                _ => SortDescending
                    ? serverModels.OrderByDescending(serverModel => serverModel.Description, NaturalStringComparer.OrdinalIgnoreCase)
                    : serverModels.OrderBy(serverModel => serverModel.Description, NaturalStringComparer.OrdinalIgnoreCase),
            };
        }

        private static int ParseMetric(string? rawValue, int fallback)
        {
            string digits = Regex.Replace(rawValue ?? string.Empty, @"[^\d]", string.Empty);

            return int.TryParse(digits, out int value) ? value : fallback;
        }

        private void ApplyStoredBlockedState()
        {
            HashSet<string> blockedServerKeys = _jsonSetting
                .GetBlockedServerKeysByGameMode()
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            foreach (ServerModel serverModel in ServerModels)
            {
                serverModel.IsBlocked = blockedServerKeys.Contains(GetServerKey(serverModel));
            }
        }

        // Firewall rules survive the app, so on launch the rules are the truth and the
        // saved state is corrected to match. Without this a rule cleared behind the
        // app's back leaves a card showing blocked while traffic flows normally
        private async Task ReconcileBlockedStateAsync()
        {
            // A mocked or partially implemented firewall service can hand back nothing
            // at all, which must not take the whole load path down with it
            Task<List<ServerModel>?>? blockedServersTask = _systemFirewallService
                .GetBlockedServersAsync(new ObservableCollection<ServerModel>(ServerModels));

            if (blockedServersTask == null)
            {
                return;
            }

            List<ServerModel>? blockedServerModels = await blockedServersTask;

            if (blockedServerModels == null)
            {
                return;
            }

            HashSet<ServerModel> blockedSet = new(blockedServerModels);

            bool driftFound = false;

            foreach (ServerModel serverModel in ServerModels)
            {
                bool isActuallyBlocked = blockedSet.Contains(serverModel);

                if (serverModel.IsBlocked != isActuallyBlocked)
                {
                    serverModel.IsBlocked = isActuallyBlocked;

                    driftFound = true;
                }
            }

            if (!driftFound)
            {
                return;
            }

            await _loggerService.LogInfoAsync("Saved blocked servers did not match the firewall, corrected from the firewall rules");

            await PersistBlockedServerKeysAsync();
        }

        // Called once the firewall rules this app created have been removed, so the
        // cards stop claiming servers are blocked when nothing is blocking them.
        // Servers whose rules could not be removed keep showing as blocked
        public async Task ClearBlockedStateAsync(IReadOnlyCollection<ServerModel>? stillBlocked = null)
        {
            foreach (ServerModel serverModel in ServerModels)
            {
                serverModel.IsBlocked = stillBlocked?.Contains(serverModel) == true;
            }

            await PersistBlockedServerKeysAsync();

            OnPropertyChanged(nameof(FilteredServerModels));
            OnPropertyChanged(nameof(BlockedServerCount));
        }

        private void ApplyStoredReadings()
        {
            Dictionary<string, string> storedReadings = _jsonSetting.GetServerReadingsByGameMode();

            if (storedReadings.Count == 0)
            {
                return;
            }

            foreach (ServerModel serverModel in ServerModels)
            {
                if (!storedReadings.TryGetValue(GetServerKey(serverModel), out string? reading))
                {
                    continue;
                }

                string[] parts = (reading ?? string.Empty).Split('|');

                if (parts.Length != 2)
                {
                    continue;
                }

                serverModel.ApplyStoredReading(parts[0], parts[1]);
            }
        }

        private Dictionary<string, string> CollectServerReadings()
        {
            Dictionary<string, string> readings = new(StringComparer.OrdinalIgnoreCase);

            foreach (ServerModel serverModel in ServerModels)
            {
                if (string.IsNullOrWhiteSpace(serverModel.Ping) || serverModel.Ping == ServerModel.PendingReading)
                {
                    continue;
                }

                readings[GetServerKey(serverModel)] = $"{serverModel.Ping}|{serverModel.PacketLoss}";
            }

            return readings;
        }

        private async Task PersistServerReadingsAsync()
        {
            await _jsonSetting.SetServerReadingsByGameModeAsync(CollectServerReadings());
        }

        private async Task PersistBlockedServerKeysAsync()
        {
            await _jsonSetting.SetBlockedServerKeysByGameModeAsync(
                ServerModels
                    .Where(serverModel => serverModel.IsBlocked)
                    .Select(serverModel => GetServerKey(serverModel))
                );
        }

        public string GetServerKey(ServerModel serverModel, bool isClustered)
        {
            return isClustered
                ? serverModel.Description
                : serverModel.Name;
        }

        private string GetServerKey(ServerModel serverModel)
        {
            return GetServerKey(serverModel, _jsonSetting.is_clustered);
        }

        public async Task RestoreLastSelectedPresetAsync()
        {
            if (!HasPresets)
            {
                await _jsonSetting.ClearLastSelectedPresetNameByGameModeAsync();

                ClearSelectedPreset();
                return;
            }

            string lastSelectedPresetName = _jsonSetting.GetLastSelectedPresetNameByGameMode();

            if (string.IsNullOrWhiteSpace(lastSelectedPresetName))
            {
                ClearSelectedPreset();
                return;
            }

            PresetModel? lastSelectedPreset = _jsonSetting.GetPresetByGameMode(_jsonSetting.game_mode, lastSelectedPresetName);

            if (lastSelectedPreset == null)
            {
                await _jsonSetting.ClearLastSelectedPresetNameByGameModeAsync();
                ClearSelectedPreset();
                return;
            }

            bool restored = await ApplyPresetAsync(lastSelectedPreset);

            if (!restored)
            {
                ClearSelectedPreset();
            }
        }

        private async Task<bool> ApplyPresetWithResetAsync(PresetModel serverPreset)
        {
            if (ServerModels.Count > 0)
            {
                bool unblocked = await PerformOperationAsync(false, ServerModels, false);

                if (!unblocked)
                {
                    return false;
                }
            }

            await SetClusterStateAsync(serverPreset.IsClustered, false);

            ObservableCollection<ServerModel> matchingServerModels = GetMatchingServerModels(serverPreset);

            if (matchingServerModels.Count == 0)
            {
                return true;
            }

            return await PerformOperationAsync(true, matchingServerModels, false);
        }

        // Which servers are blocked, how the list is grouped and which preset is
        // selected, captured so that exactly this can be put back later. Auto
        // apply takes one before it puts a preset on, so that the game closing
        // restores what was there, blocks made by hand included, instead of
        // unblocking everything
        public sealed class BlockedState(bool isClustered, HashSet<string> blockedKeys, string presetName)
        {
            public bool IsClustered { get; } = isClustered;

            public HashSet<string> BlockedKeys { get; } = blockedKeys;

            public string PresetName { get; } = presetName;

            // Compares the blocks only. The selected preset is not something the
            // user can change by blocking or unblocking a server
            public bool SameAs(BlockedState other)
                => IsClustered == other.IsClustered && BlockedKeys.SetEquals(other.BlockedKeys);
        }

        public BlockedState CaptureBlockedState()
            => new(
                _jsonSetting.is_clustered,
                ServerModels
                    .Where(serverModel => serverModel.IsBlocked)
                    .Select(serverModel => GetServerKey(serverModel))
                    .ToHashSet(StringComparer.OrdinalIgnoreCase),
                _jsonSetting.GetLastSelectedPresetNameByGameMode()
                );

        // The same steps a preset takes when it is applied, with a captured
        // state in place of the preset: everything unblocked, the grouping set
        // back, then exactly the captured servers blocked again
        public async Task<bool> RestoreBlockedStateAsync(BlockedState state)
        {
            try
            {
                if (ServerModels.Count > 0)
                {
                    bool unblocked = await PerformOperationAsync(false, ServerModels, false);

                    if (!unblocked)
                    {
                        return false;
                    }
                }

                await SetClusterStateAsync(state.IsClustered, false);

                ObservableCollection<ServerModel> serversToBlock = new(
                    ServerModels.Where(serverModel => state.BlockedKeys.Contains(GetServerKey(serverModel)))
                    );

                if (serversToBlock.Count == 0)
                {
                    return true;
                }

                return await PerformOperationAsync(true, serversToBlock, false);
            }
            finally
            {
                // Switching between clustered and unclustered forgets the selected
                // preset, and so does a preset that only partly went on at launch.
                // Auto apply chooses the next game's preset from it, so it is put
                // back however the restore went. Without this, auto apply would
                // quietly stop after one game
                await RestoreSelectedPresetAsync(state.PresetName);
            }
        }

        public async Task RestoreSelectedPresetAsync(string presetName)
        {
            if (string.IsNullOrWhiteSpace(presetName)
                || presetName.Equals(_jsonSetting.GetLastSelectedPresetNameByGameMode(), StringComparison.OrdinalIgnoreCase)
                || GetCurrentGamePreset(presetName) == null)
            {
                return;
            }

            SelectPresetByName(presetName);

            await _jsonSetting.SetLastSelectedPresetNameByGameModeAsync(presetName);
        }

        // The servers the preset blocks, including any Valve added after the preset was saved
        private ObservableCollection<ServerModel> GetMatchingServerModels(PresetModel serverPreset)
        {
            return new ObservableCollection<ServerModel>(
                ServerModels.Where(serverModel => serverPreset.BlocksServer(GetServerKey(serverModel)))
                );
        }

        private async Task ClearLastSelectedPresetByGameModeAsync()
        {
            await _jsonSetting.ClearLastSelectedPresetNameByGameModeAsync();

            ClearSelectedPreset();
        }

        private void ClearSelectedPreset()
        {
            SelectedPreset = null;
        }
    }
}
