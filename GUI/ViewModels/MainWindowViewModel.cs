using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using MUnique.OpenMU.Network.Packets;
using MuOnlineConsole.Client;
using MuOnlineConsole.Configuration;
using MuOnlineConsole.Core.Models;
using MuOnlineConsole.Core.Utilities;

namespace MuOnlineConsole.GUI.ViewModels
{
    /// <summary>
    /// View model for server information displayed in a list.
    /// </summary>
    public class ServerInfoViewModel
    {
        public ushort ServerId { get; set; }
        public byte LoadPercentage { get; set; }
        public string DisplayText => $"ID: {ServerId}, Load: {LoadPercentage}%";
    }

    /// <summary>
    /// View model for character information displayed in a list.
    /// </summary>
    public class CharacterInfoViewModel
    {
        public string Name { get; set; } = string.Empty;
        public CharacterClassNumber Class { get; set; }
        public string DisplayText => $"{Name} ({CharacterClassDatabase.GetClassName(Class)})";
    }

    /// <summary>Row of the Scope tab: a nearby object the player can interact with.</summary>
    public sealed class ScopeItemViewModel
    {
        public ushort Id { get; init; }
        public ushort RawId { get; init; }
        public string Name { get; init; } = string.Empty;
        public string Kind { get; init; } = string.Empty;
        public byte X { get; init; }
        public byte Y { get; init; }
        public double Distance { get; init; }
        public bool IsMonster { get; init; }
        public bool IsNpc { get; init; }
        public bool IsPlayer { get; init; }
        public bool IsMerchant { get; init; }
        public ushort TypeNumber { get; init; }
        public bool IsItem { get; init; }
        public bool IsMoney { get; init; }
        public IBrush Color { get; init; } = Brushes.White;

        public string Display => $"{Kind}: {Name}";
        public string Position => $"({X},{Y})  d={Distance:0.0}  id {Id}";
    }

    /// <summary>A coordinate label drawn on the map rulers.</summary>
    public sealed class MapRulerTickViewModel
    {
        public double Pixel { get; init; }
        public string Label { get; init; } = string.Empty;
    }

    /// <summary>Item stored in the vault (warehouse), rendered on an inventory-like grid.</summary>
    public sealed class VaultItemViewModel
    {
        public byte Slot { get; init; }
        public string Name { get; init; } = string.Empty;
        public Bitmap? Icon { get; init; }
        public string Display => string.IsNullOrEmpty(Name) ? "-" : Name;

        public double X => (Slot % 8) * MainWindowViewModel.InventoryCellSize;
        public double Y => (Slot / 8) * MainWindowViewModel.InventoryCellSize;
        public double Width => MainWindowViewModel.InventoryCellSize - 4;
        public double Height => MainWindowViewModel.InventoryCellSize - 4;
        public string ToolTip => $"{Name}\nSlot {Slot}\nClick: retirar al inventario";
    }

    /// <summary>Store item shown in the NPC popup as an inventory-like cell.</summary>
    public sealed class NpcStoreItemViewModel
    {
        public byte Slot { get; init; }
        public string Name { get; init; } = string.Empty;
        public string Details { get; init; } = string.Empty;
        public Bitmap? Icon { get; init; }
        public double X => (Slot % 8) * MainWindowViewModel.InventoryCellSize;
        public double Y => (Slot / 8) * MainWindowViewModel.InventoryCellSize;
        public double Width => MainWindowViewModel.InventoryCellSize - 4;
        public double Height => MainWindowViewModel.InventoryCellSize - 4;
        public string ToolTip => $"{Name}\n{Details}\nClick: comprar";
    }

    /// <summary>Button of the NPC popup (talk options, vault actions, ...).</summary>
    public sealed class NpcOptionViewModel
    {
        public string Label { get; init; } = string.Empty;
        public string Command { get; init; } = string.Empty;
    }

    /// <summary>Entry of the skill selector.</summary>
    public sealed class SkillOptionViewModel
    {
        public ushort Id { get; init; }
        public string Name { get; init; } = string.Empty;
        public string Display => Id == 0 ? "Ataque básico" : $"{Name} ({Id})";
    }

    /// <summary>
    /// The main view model for the application window.
    /// </summary>
    public partial class MainWindowViewModel : ObservableObject
    {
        private readonly ILoggerFactory _loggerFactory;
        private readonly ILogger<MainWindowViewModel> _logger;
        private readonly MuOnlineSettings _settings;
        private SimpleLoginClient? _client;
        private readonly CharacterState _characterState;
        private readonly ScopeManager _scopeManager;

        // Collections for UI binding
        [ObservableProperty] private ObservableCollection<string> _logMessages = new();
        [ObservableProperty] private ObservableCollection<ServerInfoViewModel> _serverList = new();
        [ObservableProperty] private ObservableCollection<CharacterInfoViewModel> _characterList = new();
        [ObservableProperty] private ObservableCollection<string> _scopeItems = new();
        [ObservableProperty] private ObservableCollection<ScopeItemViewModel> _scopeList = new();
        [ObservableProperty] private ScopeItemViewModel? _selectedScopeItem;
        [ObservableProperty] private ObservableCollection<VaultItemViewModel> _vaultSlots = new();
        [ObservableProperty] private bool _isNpcDialogOpen;
        [ObservableProperty] private bool _isVaultDialog;
        [ObservableProperty] private string _npcDialogTitle = string.Empty;
        [ObservableProperty] private string _npcDialogSubtitle = string.Empty;
        [ObservableProperty] private string _npcDialogHint = string.Empty;
        [ObservableProperty] private ObservableCollection<NpcStoreItemViewModel> _npcDialogItems = new();
        [ObservableProperty] private ObservableCollection<NpcStoreItemViewModel> _npcSellItems = new();
        [ObservableProperty] private ObservableCollection<NpcOptionViewModel> _npcDialogOptions = new();

        /// <summary>When true, clicking the map erases learned collisions instead of walking.</summary>
        [ObservableProperty] private bool _eraserMode;

        [ObservableProperty] private bool _showNpcSellSection = true;
        [ObservableProperty] private bool _showNpcBuySection = true;
        [ObservableProperty] private bool _hasVaultItems;
        [ObservableProperty] private string _vaultSummary = "Vault: cerrado";
        [ObservableProperty] private ObservableCollection<SkillOptionViewModel> _skillOptions = new();
        [ObservableProperty] private SkillOptionViewModel? _selectedSkillOption;
        private bool _fillingSkills;
        private string _scopeSignature = string.Empty;
        private ushort _announcedSkillId;

        /// <summary>True while the scope context menu is open (pauses list rebuilds).</summary>
        public bool IsScopeMenuOpen { get; set; }

        [ObservableProperty] private ObservableCollection<string> _inventoryItems = new();
        [ObservableProperty] private ObservableCollection<InventorySlotViewModel> _inventorySlots = new();
        [ObservableProperty] private ObservableCollection<InventorySlotViewModel> _equippedSlots = new();
        [ObservableProperty] private ObservableCollection<string> _skillItems = new();
        [ObservableProperty] private ObservableCollection<KeyValuePair<string, string>> _characterStatsList = new();

        // Map related collections and properties
        [ObservableProperty] private ObservableCollection<MapObjectViewModel> _mapObjects = new();
        private readonly ConcurrentDictionary<ushort, MapObjectViewModel> _mapObjectDictionary = new();

        /// <summary>Background image of the current map (oriented like the collision overlay).</summary>
        [ObservableProperty] private Bitmap? _mapBackground;
        private int _mapBackgroundMapId = -1;

        /// <summary>
        /// Semi-transparent overlay showing blocked terrain cells for the current map.
        /// </summary>
        [ObservableProperty] private Bitmap? _terrainOverlay;
        private int _terrainOverlayMapId = -1;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(MapWidth))]
        [NotifyPropertyChangedFor(nameof(MapHeight))]
        private double _mapScale = 2.1;
        [ObservableProperty] private double _mapOffsetX = 0;
        [ObservableProperty] private double _mapOffsetY = 0;
        private const double MaxMapScale = 32.0; // wide range for close inspection
        private const double MinMapScale = 0.25;
        private const double ScaleStep = 1.2;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(WindowTitle))]
        [NotifyPropertyChangedFor(nameof(ConnectionStatus))]
        [NotifyPropertyChangedFor(nameof(CharacterInfo))]
        [NotifyPropertyChangedFor(nameof(CanConnectServer))]
        [NotifyPropertyChangedFor(nameof(CanRefreshServers))]
        [NotifyPropertyChangedFor(nameof(CanConnectGameServer))]
        [NotifyPropertyChangedFor(nameof(CanSelectCharacter))]
        private ClientConnectionState _currentState = ClientConnectionState.Initial;

        public bool IsInGame => CurrentState == ClientConnectionState.InGame;

        [ObservableProperty]
        [NotifyCanExecuteChangedFor(nameof(ConnectGameServerCommand))]
        private ServerInfoViewModel? _selectedServer;

        [ObservableProperty]
        [NotifyCanExecuteChangedFor(nameof(SelectCharacterCommand))]
        private CharacterInfoViewModel? _selectedCharacter;

        [ObservableProperty]
        private string _inputText = string.Empty;

        [ObservableProperty]
        private string _chatInput = string.Empty;

        [ObservableProperty]
        private bool _showHelp;

        public string CommandsHelp => string.Join(Environment.NewLine, new[]
        {
            "CONEXIÓN",
            "  cs                      Conectar al ConnectServer",
            "  connect <id>            Conectar al GameServer",
            "  select <nombre>         Elegir personaje",
            "",
            "ESTADO",
            "  state                   Nivel, EXP, HP, mapa y posición",
            "  stats | inv | skills    Mostrar stats, inventario o skills",
            "  monsters                NPCs/monstruos en rango",
            "",
            "MOVIMIENTO",
            "  walkto <x> <y>          Caminar con A* esquivando muros",
            "  walk <dir> [dir...]     Pasos manuales (0=O,2=S,4=E,6=N)",
            "  pickup <near|id>        Levantar item",
            "  players                 Jugadores en rango",
            "  follow <nombre|id>      Seguir a otro jugador (para ser carreado)",
            "  stopfollow              Dejar de seguir",
            "",
            "COMBATE",
            "  attack <id>             Ataque básico",
            "  skill <id> <target>     Skill sobre un objetivo",
            "  skillnear <id>          Skill al enemigo más cercano",
            "  setskill <id|0>         Elegir skill para clicks/farm (0 = básico)",
            "  engage <id>             Ir al objetivo y atacarlo con la skill elegida",
            "  engagenear              Atacar al monstruo más cercano",
            "  farm | stopfarm         Helper automático on/off",
            "",
            "INVENTARIO / EQUIPO",
            "  inv                     Ver inventario y zen",
            "  refreshinv              Re-sincronizar inventario",
            "  equip <slot> [eq]       Equipar item (slot de inventario)",
            "  unequip <eq> [slot]     Desequipar item",
            "  use <slot>              Usar/consumir item (poción)",
            "  buy <npcSlot> | sell <slot>   Comprar/vender en NPC (abre la tienda sola)",
            "  selljunk [confirm]      Lista y vende junk (pide 'confirm'; conserva joyas/+3/Luck)",
            "  shop | npc               Abrir tienda / listar NPCs con nombre",
            "  vault                   Abrir el vault (baúl)",
            "  deposit <slot> | withdraw <slot>   Guardar / sacar del vault",
            "  chaos [tipo confirm]    Chaos Machine (crear items)",
            "  jewelmix <joya> <10|20|30> | jewelmix unmix <slot>",
            "",
            "TRADE",
            "  trade <playerId>        Pedir trade",
            "  tradeaccept|tradedecline",
            "  tradeadd <slot>         Poner item en el trade",
            "  trademoney <zen>        Poner zen en el trade",
            "  tradeok | tradecancel | tradeinfo",
            "",
            "SOCIAL",
            "  say <texto>             Chat público",
            "  whisper <pj> <texto>    Mensaje privado",
            "  talk <id|near>          Hablar con un NPC",
        });

        // Bindable properties for UI display
        public string WindowTitle => $"MU Console Client - {_characterState?.Name ?? "No Character"} ({CharacterClassDatabase.GetClassName(_characterState?.Class ?? CharacterClassNumber.DarkWizard)}) - {CurrentState}";
        public string ConnectionStatus => $"State: {CurrentState}";
        public string CharacterInfo => IsInGame ? $"Char: {_characterState.Name}, Lvl: {_characterState.Level} ({_characterState.MasterLevel}), Map: {MapDatabase.GetMapName(_characterState.MapId)} ({_characterState.PositionX},{_characterState.PositionY})" : "Not In Game";
        public string CharacterStatsDisplay => IsInGame ? _characterState.GetStatsDisplay() : "N/A";

        public string CharHealthDisplay => IsInGame ? $"{_characterState.CurrentHealth}/{_characterState.MaximumHealth}" : "N/A";
        public double CharHealthPercentage => IsInGame && _characterState.MaximumHealth > 0 ? (_characterState.CurrentHealth / (double)_characterState.MaximumHealth) * 100 : 0;

        public string CharManaDisplay => IsInGame ? $"{_characterState.CurrentMana}/{_characterState.MaximumMana}" : "N/A";
        public double CharManaPercentage => IsInGame && _characterState.MaximumMana > 0 ? (_characterState.CurrentMana / (double)_characterState.MaximumMana) * 100 : 0;

        public string InventorySummary
        {
            get
            {
                if (!IsInGame)
                {
                    return "N/A";
                }

                int capacity = (8 + _characterState.InventoryExpansionState) * 8;
                return $"Zen: {_characterState.InventoryZen:N0}   |   Items: {_characterState.GetInventoryItems().Count}/{capacity}   |   Expansion: {_characterState.InventoryExpansionState}";
            }
        }

        // Calculating experience percentage
        public string CharExperienceDisplay
        {
            get
            {
                if (!IsInGame || _characterState.ExperienceNeededForCurrentLevel == 0) return "N/A";
                return $"{_characterState.ExperiencePercentage:F1}%";
            }
        }
        public double CharExperiencePercentage
        {
            get
            {
                if (!IsInGame || _characterState.ExperienceNeededForCurrentLevel == 0) return 0;
                return _characterState.ExperiencePercentage;
            }
        }

        public string CharLevelDisplay => IsInGame ? $"{_characterState.Level}" : "N/A";
        public int CharStrength => IsInGame ? _characterState.Strength : 0;
        public int CharAgility => IsInGame ? _characterState.Agility : 0;
        public int CharVitality => IsInGame ? _characterState.Vitality : 0;
        public int CharEnergy => IsInGame ? _characterState.Energy : 0;
        public int CharCommand => IsInGame ? _characterState.Leadership : 0;
        public string CharShieldDisplay => IsInGame ? $"{_characterState.CurrentShield}/{_characterState.MaximumShield}" : "N/A";
        public string CharAbilityDisplay => IsInGame ? $"{_characterState.CurrentAbility}/{_characterState.MaximumAbility}" : "N/A";


        // CanExecute properties for commands
        public bool CanConnectServer => CurrentState == ClientConnectionState.Initial || CurrentState == ClientConnectionState.Disconnected;
        public bool CanRefreshServers => CurrentState == ClientConnectionState.ConnectedToConnectServer || CurrentState == ClientConnectionState.ReceivedServerList;
        public bool CanConnectGameServer => SelectedServer != null && CurrentState == ClientConnectionState.ReceivedServerList;
        public bool CanSelectCharacter => CurrentState == ClientConnectionState.ConnectedToGameServer && CharacterList.Any();
        public bool CanInteractWithServerList => CurrentState == ClientConnectionState.ConnectedToConnectServer || CurrentState == ClientConnectionState.ReceivedServerList;

        /// <summary>Servers tab is only shown when explicitly enabled in the configuration.</summary>
        public bool ShowServersTab => _settings.ShowServerTab
            && (CurrentState == ClientConnectionState.ConnectedToConnectServer || CurrentState == ClientConnectionState.ReceivedServerList);

        /// <summary>The character list is only useful right before entering the game.</summary>
        public bool ShowCharactersTab => CurrentState == ClientConnectionState.ConnectedToGameServer;

        [ObservableProperty]
        private bool _isAutoScrollEnabled = true;

        // Event for requesting UI scroll
        public event EventHandler? ScrollToLogEndRequested;

        /// <summary>
        /// Raised when the map view should re-center on the player (pixel coordinates inside the map).
        /// The view decides whether to follow, because panning is owned by the ScrollViewer.
        /// </summary>
        public event EventHandler<(double X, double Y)>? MapCenterRequested;

        /// <summary>Raised to pan the map view by a pixel delta (keyboard/programmatic panning).</summary>
        public event EventHandler<(double Dx, double Dy)>? MapPanRequested;

        public void PanMap(double dx, double dy)
        {
            if (!Dispatcher.UIThread.CheckAccess())
            {
                Dispatcher.UIThread.Post(() => PanMap(dx, dy));
                return;
            }

            FollowMapPlayer = false;
            MapPanRequested?.Invoke(this, (dx, dy));
        }

        /// <summary>Centers the map on the player and resumes following.</summary>
        public void CenterMapOnPlayer()
        {
            if (!Dispatcher.UIThread.CheckAccess())
            {
                Dispatcher.UIThread.Post(CenterMapOnPlayer);
                return;
            }

            FollowMapPlayer = true;
            RaiseMapCenterRequested();
        }

        /// <summary>When true the map keeps the player centered; manual scrolling turns it off.</summary>
        private bool _followMapPlayer = false;
        public bool FollowMapPlayer
        {
            get => _followMapPlayer;
            set
            {
                if (_followMapPlayer == value) return;
                _followMapPlayer = value;
                OnPropertyChanged();
            }
        }

        /// <summary>Player position in map pixels, for the camera.</summary>
        public (double X, double Y) PlayerMapPoint => (_characterState.PositionX * MapScale, (MaxMapCoordinate - _characterState.PositionY) * MapScale);

        /// <summary>Player tile, for the camera bounds check.</summary>
        public (int X, int Y) PlayerTile => (_characterState.PositionX, _characterState.PositionY);

        // Properties for Canvas size (the map grid is 256x256 cells, 0..255)
        public double MapWidth => 256 * MapScale;
        public double MapHeight => 256 * MapScale;

        private const byte MaxMapCoordinate = 255;

        private Size _currentMapContainerSize = new Size();

        // Design time constructor
        public MainWindowViewModel() : this(null!, null!, true) { }

        /// <summary>
        /// Initializes a new instance of the <see cref="MainWindowViewModel"/> class.
        /// </summary>
        /// <param name="loggerFactory">The logger factory.</param>
        /// <param name="settings">The application settings.</param>
        /// <param name="designMode">A flag indicating if the view model is in design mode.</param>
        public MainWindowViewModel(ILoggerFactory loggerFactory, MuOnlineSettings settings, bool designMode = false)
        {
            if (designMode)
            {
                // Load sample data for the designer
                _logMessages.Add("Designer Mode: Log message 1");
                _logMessages.Add("Designer Mode: Log message 2");
                _serverList.Add(new ServerInfoViewModel { ServerId = 0, LoadPercentage = 50 });
                _serverList.Add(new ServerInfoViewModel { ServerId = 1, LoadPercentage = 20 });
                _characterList.Add(new CharacterInfoViewModel { Name = "TestChar1", Class = CharacterClassNumber.BladeKnight });
                _characterList.Add(new CharacterInfoViewModel { Name = "TestChar2", Class = CharacterClassNumber.SoulMaster });
                _scopeItems.Add("ID: 12AB (Player: TestPlayer) at [100,120]");
                _scopeItems.Add("ID: C001 (NPC: Guard) at [110,115]");
                _inventoryItems.Add("Slot  12: Kris +15 +Skill +Luck +16 Opt (Dur: 20)");
                _skillItems.Add("ID: 6     Level: 1");
                _currentState = ClientConnectionState.ReceivedServerList;
                _settings = new MuOnlineSettings();
                _logger = new LoggerFactory().CreateLogger<MainWindowViewModel>();
                _characterState = new CharacterState(new LoggerFactory());
                _scopeManager = new ScopeManager(new LoggerFactory(), _characterState);

                _characterStatsList.Add(new KeyValuePair<string, string>("HP", "100 / 100"));
                _characterStatsList.Add(new KeyValuePair<string, string>("Mana", "50 / 50"));
                _characterStatsList.Add(new KeyValuePair<string, string>("Strength", "25"));
            }
            else
            {
                _loggerFactory = loggerFactory ?? throw new ArgumentNullException(nameof(loggerFactory));
                _logger = _loggerFactory.CreateLogger<MainWindowViewModel>();
                _settings = settings ?? throw new ArgumentNullException(nameof(settings));
                _characterState = new CharacterState(_loggerFactory);
                _scopeManager = new ScopeManager(_loggerFactory, _characterState);
                _inventoryScale = Math.Clamp(_settings.InventoryScale <= 0 ? 1.0 : _settings.InventoryScale, 0.5, 3.0);
            }

        }

        /// <summary>
        /// Initializes and starts the SimpleLoginClient in a separate task.
        /// </summary>
        public void InitializeClient()
        {
            _client = new SimpleLoginClient(_loggerFactory, _settings, this, _characterState, _scopeManager);
            Task.Run(() => _client.RunAsync());
        }

        // --- Methods to update UI from other threads ---

        /// <summary>
        /// Updates the connection state and notifies dependent properties and commands.
        /// </summary>
        /// <param name="newState">The new client connection state.</param>
        public void UpdateConnectionState(ClientConnectionState newState)
        {
            Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (_currentState == newState) return;

                SetProperty(ref _currentState, newState, nameof(CurrentState));

                OnPropertyChanged(nameof(WindowTitle));
                OnPropertyChanged(nameof(ConnectionStatus));
                OnPropertyChanged(nameof(CharacterInfo));
                OnPropertyChanged(nameof(IsInGame));
                OnPropertyChanged(nameof(CanConnectServer));
                OnPropertyChanged(nameof(CanRefreshServers));
                OnPropertyChanged(nameof(CanConnectGameServer));
                OnPropertyChanged(nameof(CanSelectCharacter));
                OnPropertyChanged(nameof(CanInteractWithServerList));
                OnPropertyChanged(nameof(ShowServersTab));
                OnPropertyChanged(nameof(ShowCharactersTab));

                // Automatic step-by-step flow: when the server tab is hidden, pick the first
                // game server as soon as the connect server returns the list.
                if (newState == ClientConnectionState.ReceivedServerList
                    && !_settings.ShowServerTab
                    && _settings.AutoConnectGameServer
                    && ServerList.Count > 0)
                {
                    SelectedServer = ServerList[0];
                    _ = ConnectGameServer();
                }

                ConnectServerCommand.NotifyCanExecuteChanged();
                RefreshServersCommand.NotifyCanExecuteChanged();
                ConnectGameServerCommand.NotifyCanExecuteChanged();
                SelectCharacterCommand.NotifyCanExecuteChanged();
                PickupNearestCommand.NotifyCanExecuteChanged();
                ShowStatsCommand.NotifyCanExecuteChanged();
                ShowInventoryCommand.NotifyCanExecuteChanged();
                ShowSkillsCommand.NotifyCanExecuteChanged();
                SendInputCommand.NotifyCanExecuteChanged();
                OnPropertyChanged(nameof(CanInteractWithServerList));

                switch (newState)
                {
                    case ClientConnectionState.ConnectedToGameServer:
                        AddLogMessage("Connected to Game Server. Select a character using the 'Characters' tab and the 'Select Character' button.", LogLevel.Information);
                        break;
                    case ClientConnectionState.InGame:
                        AddLogMessage("Entered game world. Available commands: scope, move, walk, walkto, pickup, stats, inv, skills, clearlog, exit.", LogLevel.Information);
                        break;
                    case ClientConnectionState.ReceivedServerList:
                        AddLogMessage("Server list received. Select a server in the 'Servers' tab and press 'Connect Game Server'. Or type 'refresh'.", LogLevel.Information);
                        break;
                    case ClientConnectionState.ConnectedToConnectServer:
                        AddLogMessage("Connected to Connect Server. Waiting for server list or type 'refresh'.", LogLevel.Debug);
                        break;
                    case ClientConnectionState.Disconnected:
                        AddLogMessage("Disconnected. Use 'Connect Server' button to reconnect.", LogLevel.Warning);
                        ServerList.Clear(); CharacterList.Clear(); ScopeItems.Clear();
                        InventoryItems.Clear(); SkillItems.Clear();
                        break;
                }
            });
        }

        /// <summary>
        /// Adds a log message to the UI log display.
        /// </summary>
        /// <param name="message">The log message.</param>
        /// <param name="level">The log level.</param>
        public void AddLogMessage(string message, LogLevel level = LogLevel.Information)
        {
            string prefix = level switch
            {
                LogLevel.Error => "[ERROR] ",
                LogLevel.Warning => "[WARN] ",
                LogLevel.Information => "[INFO] ",
                LogLevel.Debug => "[DEBUG] ",
                LogLevel.Trace => "[TRACE] ",
                _ => ""
            };

            string fullMessage = $"{DateTime.Now:HH:mm:ss.fff} {prefix}{message}";

            Dispatcher.UIThread.InvokeAsync(() =>
            {
                const int maxLogMessages = 500;
                if (LogMessages.Count >= maxLogMessages) { LogMessages.RemoveAt(0); }
                LogMessages.Add(fullMessage);

                if (IsAutoScrollEnabled)
                {
                    ScrollToLogEndRequested?.Invoke(this, EventArgs.Empty);
                }
            });
        }

        /// <summary>
        /// Displays the list of servers in the UI.
        /// </summary>
        /// <param name="servers">The list of server information.</param>
        public void DisplayServerList(List<ServerInfo> servers)
        {
            Dispatcher.UIThread.InvokeAsync(() =>
           {
               ServerList.Clear();
               foreach (var server in servers)
               {
                   ServerList.Add(new ServerInfoViewModel { ServerId = server.ServerId, LoadPercentage = server.LoadPercentage });
               }
               SelectedServer = null;

               // Step-by-step flow: when the Servers tab is hidden, pick the first server automatically.
               if (!_settings.ShowServerTab && _settings.AutoConnectGameServer
                   && CurrentState == ClientConnectionState.ReceivedServerList && ServerList.Count > 0)
               {
                   SelectedServer = ServerList[0];
                   _ = ConnectGameServer();
               }
           });
        }

        /// <summary>
        /// Displays the list of characters in the UI.
        /// </summary>
        /// <param name="characters">The list of character name and class pairs.</param>
        /// <summary>
        /// Selects the character automatically after the list arrives (the last used one, or the
        /// first). Reconnects used to stop here and the server drops idle character-select sessions.
        /// </summary>
        public void AutoSelectCharacter(string? preferredName = null)
        {
            Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (CharacterList.Count == 0 || CurrentState != ClientConnectionState.ConnectedToGameServer)
                {
                    return;
                }

                var target = (!string.IsNullOrWhiteSpace(preferredName)
                        ? CharacterList.FirstOrDefault(c => string.Equals(c.Name, preferredName, StringComparison.OrdinalIgnoreCase))
                        : null)
                    ?? CharacterList[0];

                SelectedCharacter = target;
                SelectCharacterCommand.NotifyCanExecuteChanged();
                if (CanSelectCharacter)
                {
                    AddLogMessage($"🧍 Auto-seleccionando {target.Name}...", LogLevel.Information);
                    SelectCharacterCommand.Execute(null);
                }
            });
        }

        public void DisplayCharacterList(List<(string Name, CharacterClassNumber Class)> characters)
        {
            Dispatcher.UIThread.InvokeAsync(() =>
            {
                CharacterList.Clear();
                foreach (var character in characters)
                {
                    CharacterList.Add(new CharacterInfoViewModel { Name = character.Name, Class = character.Class });
                }
                SelectedCharacter = null;

                SelectCharacterCommand.NotifyCanExecuteChanged();
                OnPropertyChanged(nameof(CanSelectCharacter));

                if (characters.Any())
                {
                    AddLogMessage("Character list received. Select a character using the 'Characters' tab and the 'Select Character' button.", LogLevel.Information);
                }
                else
                {
                    AddLogMessage("Character list received, but no characters found on the account.", LogLevel.Warning);
                }

            });
        }

        /// <summary>Rebuilds the wall overlay after a new collision was learned.</summary>
        public void InvalidateTerrainOverlay(int mapId)
        {
            Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (_terrainOverlayMapId == mapId)
                {
                    _terrainOverlayMapId = -1;
                    RefreshTerrainOverlay();
                }
            });
        }

        /// <summary>
        /// Updates the character state display properties.
        /// </summary>
        public void UpdateCharacterStateDisplay()
        {
            Dispatcher.UIThread.InvokeAsync(() =>
            {
                OnPropertyChanged(nameof(CharacterInfo));
                OnPropertyChanged(nameof(WindowTitle));
                OnPropertyChanged(nameof(IsInGame));

                // Note: do NOT rebuild the inventory/skills here; this runs on every HP/EXP packet
                // and would constantly recreate the item views (closing tooltips and drags).
                UpdateStatsDisplay();
            });
        }

        /// <summary>
        /// Updates the scope items display in the UI.
        /// </summary>
        public void UpdateScopeDisplay()
        {
            Dispatcher.UIThread.InvokeAsync(() =>
            {
                // Do not rebuild the list while a context menu is open: recreating the rows would
                // close the flyout (monsters and players move constantly and change the list).
                if (IsScopeMenuOpen)
                {
                    return;
                }

                ScopeItems.Clear();
                ScopeList.Clear();
                var rows = new List<ScopeItemViewModel>();
                ushort selectedId = SelectedScopeItem?.Id ?? 0;

                int CharX = _characterState.PositionX;
                int CharY = _characterState.PositionY;

                foreach (var p in _scopeManager.GetScopeItems(ScopeObjectType.Player).OfType<PlayerScopeObject>())
                {
                    rows.Add(new ScopeItemViewModel
                    {
                        Id = p.Id,
                        RawId = p.RawId,
                        Name = p.Name,
                        Kind = p.Id == _characterState.Id ? "Yo" : (_characterState.IsPartyMember(p.Name) ? "Party" : "Player"),
                        X = p.PositionX,
                        Y = p.PositionY,
                        Distance = Distance(p.PositionX, p.PositionY, CharX, CharY),
                        IsPlayer = p.Id != _characterState.Id,
                        Color = p.Id == _characterState.Id ? Brushes.Yellow : (_characterState.IsPartyMember(p.Name) ? Brushes.DodgerBlue : Brushes.White),
                    });
                }

                foreach (var n in _scopeManager.GetScopeItems(ScopeObjectType.Npc).OfType<NpcScopeObject>())
                {
                    bool isNpc = NpcDatabase.IsNpc(n.TypeNumber);
                    bool isMerchant = NpcDatabase.IsMerchant(n.TypeNumber);
                    rows.Add(new ScopeItemViewModel
                    {
                        Id = n.Id,
                        RawId = n.RawId,
                        Name = NpcDatabase.GetNpcName(n.TypeNumber),
                        Kind = isNpc ? (isMerchant ? "Mercader" : "NPC") : "Monstruo",
                        X = n.PositionX,
                        Y = n.PositionY,
                        Distance = Distance(n.PositionX, n.PositionY, CharX, CharY),
                        IsNpc = isNpc,
                        IsMonster = !isNpc,
                        IsMerchant = isMerchant,
                        TypeNumber = n.TypeNumber,
                        Color = isNpc ? (isMerchant ? Brushes.Gold : Brushes.LightGreen) : Brushes.OrangeRed,
                    });
                }

                foreach (var i in _scopeManager.GetScopeItems(ScopeObjectType.Item).OfType<ItemScopeObject>())
                {
                    rows.Add(new ScopeItemViewModel
                    {
                        Id = i.Id,
                        RawId = i.RawId,
                        Name = i.ItemDescription,
                        Kind = "Item",
                        X = i.PositionX,
                        Y = i.PositionY,
                        Distance = Distance(i.PositionX, i.PositionY, CharX, CharY),
                        IsItem = true,
                        Color = Brushes.Cyan,
                    });
                }

                foreach (var m in _scopeManager.GetScopeItems(ScopeObjectType.Money).OfType<MoneyScopeObject>())
                {
                    rows.Add(new ScopeItemViewModel
                    {
                        Id = m.Id,
                        RawId = m.RawId,
                        Name = $"{m.Amount:N0} zen",
                        Kind = "Zen",
                        X = m.PositionX,
                        Y = m.PositionY,
                        Distance = Distance(m.PositionX, m.PositionY, CharX, CharY),
                        IsMoney = true,
                        Color = Brushes.Gold,
                    });
                }

                string signature = string.Join("|", rows.OrderBy(r => r.Id)
                    .Select(r => $"{r.Id}:{r.X}:{r.Y}:{r.Name}:{r.Kind}"));
                if (signature == _scopeSignature && ScopeList.Count > 0)
                {
                    // Nothing relevant changed: keep the list instance so an open context menu
                    // (and the selection) is not destroyed by constant scope packets.
                    return;
                }
                _scopeSignature = signature;

                foreach (var row in rows.OrderBy(r => r.Distance))
                {
                    ScopeList.Add(row);
                    ScopeItems.Add(row.Display + " " + row.Position);
                }

                SelectedScopeItem = ScopeList.FirstOrDefault(r => r.Id == selectedId);
            });
        }

        private static double Distance(byte x, byte y, int fromX, int fromY)
            => Math.Sqrt(Math.Pow(x - fromX, 2) + Math.Pow(y - fromY, 2));

        /// <summary>
        /// Updates the inventory items display in the UI.
        /// </summary>
        public void UpdateInventoryDisplay()
        {
            Dispatcher.UIThread.InvokeAsync(() =>
            {
                InventoryItems.Clear();
                InventoryItems.Add($"Zen: {_characterState.InventoryZen:N0}");
                InventoryItems.Add($"Expansion: {_characterState.InventoryExpansionState}");
                InventoryItems.Add("--- Items ---");

                var currentItems = _characterState.GetInventoryItems();
                if (!currentItems.Any())
                {
                    InventoryItems.Add("(Inventory is empty)");
                }
                else
                {
                    foreach (var kvp in currentItems.OrderBy(kv => kv.Key))
                    {
                        string formattedItem = _characterState.FormatInventoryItem(kvp.Key, kvp.Value);
                        InventoryItems.Add(formattedItem);
                    }
                }
                InventoryItems.Add("-------------");

                BuildEquippedGrid();
                BuildInventoryGrid();
                BuildVaultGrid();
                BuildNpcSellList();
                OnPropertyChanged(nameof(InventorySummary));
                OnPropertyChanged(nameof(CharacterZenLine));
            });
        }

        /// <summary>
        /// Builds the 8x8 inventory grid with one view model per slot.
        /// </summary>
        private static readonly Dictionary<string, Bitmap?> IconCache = new();

        private static Bitmap? LoadItemIcon(string relativePath)
        {
            if (IconCache.TryGetValue(relativePath, out var cached)) return cached;
            Bitmap? bitmap = null;
            try
            {
                using var stream = AssetLoader.Open(new Uri($"avares://MuOnlineConsole/{relativePath}"));
                bitmap = new Bitmap(stream);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[ICON] failed to load {relativePath}: {ex.Message}");
            }
            IconCache[relativePath] = bitmap;
            return bitmap;
        }

        /// <summary>Returns the icon image and a short badge for an item category.</summary>
        private static (Bitmap? Image, string Icon, IBrush Brush) GetItemIcon(byte[] data)
        {
            byte group = data.Length >= 6 ? (byte)(data[5] >> 4) : (byte)0;
            short id = data.Length >= 1 ? data[0] : (short)0;

            // Prefer the real rendered icon when we have a mapping for this item.
            var realIcon = ItemIcons.Get(group, id);
            if (realIcon != null)
            {
                return (LoadItemIcon($"Assets/ItemsReal/{realIcon}.webp"), string.Empty, Brushes.Transparent);
            }

            string file = group switch
            {
                0 => "sword",
                1 => "axe",
                2 => "axe",
                3 => "sword",
                4 => "bow",
                5 => "staff",
                6 => "shield",
                7 => "helm",
                8 => "armor",
                9 => "pants",
                10 => "gloves",
                11 => "boots",
                12 => id <= 6 ? "wings" : "jewel",
                13 => id >= 12 ? "pendant" : "ring",
                14 => (id == 11 || id >= 32) ? "box" : "potion",
                15 => "scroll",
                _ => "misc"
            };

            return (LoadItemIcon($"Assets/Items/{file}.png"), string.Empty, Brushes.Transparent);
        }

        private static readonly string[] EquipmentLabels =
        {
            "Weapon", "Shield", "Helm", "Armor", "Pants", "Gloves", "Boots", "Wings", "Pet", "Pendant", "Ring1", "Ring2"
        };

        private void BuildEquippedGrid()
        {
            EquippedSlots.Clear();
            var items = _characterState.GetInventoryItems();
            var emptyBackground = new SolidColorBrush(Color.Parse("#14FFFFFF"));
            var filledBackground = new SolidColorBrush(Color.Parse("#2A4FA3FF"));

            for (byte slot = 0; slot < EquipmentLabels.Length; slot++)
            {
                var entry = new InventorySlotViewModel
                {
                    Slot = slot,
                    SlotLabel = EquipmentLabels[slot],
                    Background = emptyBackground
                };

                if (items.TryGetValue(slot, out var data) && data != null)
                {
                    string name = _characterState.GetItemName(data);
                    string details = _characterState.GetItemDetails(data);
                    entry.HasItem = true;
                    entry.Name = name;
                    entry.LevelText = _characterState.GetShortDetails(data);
                    entry.IconImage = GetItemIcon(data).Image;
                    entry.ToolTip = $"{EquipmentLabels[slot]} (slot {slot}): {name} {details}";
                    entry.Background = filledBackground;
                    entry.Foreground = Brushes.White;
                }
                else
                {
                    entry.Name = "-";
                    entry.ToolTip = $"{EquipmentLabels[slot]}: empty";
                }

                EquippedSlots.Add(entry);
            }
        }

        public const double InventoryCellSize = 52;

        /// <summary>Grid background brush sized to the current inventory cell size.</summary>
        public IBrush InventoryGridBrush { get; } = BuildInventoryGridBrush(InventoryCellSize);

        private static IBrush BuildInventoryGridBrush(double cell)
        {
            var group = new DrawingGroup();
            group.Children.Add(new GeometryDrawing
            {
                Brush = Brushes.Transparent,
                Geometry = new RectangleGeometry(new Rect(0, 0, cell, cell))
            });

            var pen = new Pen(new SolidColorBrush(Color.Parse("#22FFFFFF")), 1);
            group.Children.Add(new GeometryDrawing
            {
                Pen = pen,
                Geometry = new GeometryGroup
                {
                    Children =
                    {
                        new LineGeometry(new Point(0, 0), new Point(cell, 0)),
                        new LineGeometry(new Point(0, 0), new Point(0, cell))
                    }
                }
            });

            return new DrawingBrush(group)
            {
                TileMode = TileMode.Tile,
                Stretch = Stretch.None,
                DestinationRect = new RelativeRect(0, 0, cell, cell, RelativeUnit.Absolute)
            };
        }

        public double InventoryGridWidth => 8 * InventoryCellSize;
        public double InventoryGridHeight => (8 + _characterState.InventoryExpansionState) * InventoryCellSize;

        /// <summary>Merchant grid: 8 columns by 8 rows.</summary>
        public double StoreGridWidth => 8 * InventoryCellSize;
        public double StoreGridHeight => 8 * InventoryCellSize;

        /// <summary>Warehouse grid: 8 columns by 15 rows (Season 6 storage).</summary>
        public double VaultGridWidth => 8 * InventoryCellSize;
        public double VaultGridHeight => 15 * InventoryCellSize;

        private void BuildInventoryGrid()
        {
            InventorySlots.Clear();

            var items = _characterState.GetInventoryItems();
            var filledBackground = new SolidColorBrush(Color.Parse("#2AFFFFFF"));

            // Inventory slots start at 12; equipment slots (0-11) are shown separately.
            foreach (var kv in items.Where(kv => kv.Key >= 12).OrderBy(kv => kv.Key))
            {
                byte slot = kv.Key;
                var data = kv.Value;
                if (data == null) continue;

                var (w, h) = ItemSizes.Get(data);
                // Inventory slots start at 12; the visible grid is 8x8 starting at slot 12.
                int visualIndex = slot - 12;
                int col = visualIndex % 8;
                int row = visualIndex / 8;

                string name = _characterState.GetItemName(data);
                string details = _characterState.GetItemDetails(data);

                var (iconImage, icon, iconBrush) = GetItemIcon(data);
                var entry = new InventorySlotViewModel
                {
                    Slot = slot,
                    HasItem = true,
                    Name = name,
                    LevelText = _characterState.GetShortDetails(data),
                    IconImage = iconImage,
                    Icon = icon,
                    IconBrush = iconBrush,
                    ToolTip = $"{name}\n{details.Trim()}\nSlot {slot}  ({w}×{h})",
                    Background = filledBackground,
                    X = col * InventoryCellSize,
                    Y = row * InventoryCellSize,
                    Width = (w * InventoryCellSize) - 4,
                    Height = (h * InventoryCellSize) - 4
                };

                if (details.Contains("+Exc", StringComparison.OrdinalIgnoreCase)) entry.Foreground = Brushes.LightGreen;
                else if (details.Contains("+Luck", StringComparison.OrdinalIgnoreCase)) entry.Foreground = Brushes.Gold;
                else if (details.Contains("+Skill", StringComparison.OrdinalIgnoreCase)) entry.Foreground = Brushes.DeepSkyBlue;
                else entry.Foreground = Brushes.Gainsboro;

                InventorySlots.Add(entry);
            }

            OnPropertyChanged(nameof(InventoryGridWidth));
            OnPropertyChanged(nameof(InventoryGridHeight));
        }

        /// <summary>Fills the "sell" section of the NPC popup with the player's inventory items.</summary>
        private void BuildNpcSellList()
        {
            NpcSellItems.Clear();
            foreach (var kv in _characterState.GetInventoryItems().Where(k => k.Key >= 12).OrderBy(k => k.Key))
            {
                if (kv.Value == null) continue;
                NpcSellItems.Add(new NpcStoreItemViewModel
                {
                    Slot = kv.Key,
                    Name = _characterState.GetItemName(kv.Value),
                    Details = _characterState.GetShortDetails(kv.Value),
                });
            }
        }

        /// <summary>Returns the scope object at (or next to) the given tile, if any.</summary>
        public ScopeItemViewModel? FindScopeItemAt(int x, int y)
        {
            return ScopeList
                .Where(r => Math.Abs(r.X - x) <= 1 && Math.Abs(r.Y - y) <= 1)
                .OrderBy(r => r.IsItem ? 0 : r.IsMonster ? 1 : r.IsNpc ? 2 : 3)
                .FirstOrDefault();
        }

        private void BuildVaultGrid()
        {
            VaultSlots.Clear();
            var items = _characterState.VaultItems;
            foreach (var kv in items.OrderBy(k => k.Key))
            {
                if (kv.Value == null) continue;
                VaultSlots.Add(new VaultItemViewModel
                {
                    Slot = kv.Key,
                    Name = _characterState.GetItemName(kv.Value),
                    Icon = GetItemIcon(kv.Value).Image,
                });
            }

            HasVaultItems = VaultSlots.Count > 0;
            VaultSummary = $"Vault: {VaultSlots.Count} items · {_characterState.VaultZen:N0} zen";
            OnPropertyChanged(nameof(VaultZenLine));
            OnPropertyChanged(nameof(CharacterZenLine));
        }

        /// <summary>Zen shown in the vault popup, mirroring the inventory summary.</summary>
        public string CharacterZenLine => $"Tu zen: {_characterState.InventoryZen:N0}";
        public string VaultZenLine => $"Baúl: {_characterState.VaultZen:N0} zen · {VaultSlots.Count} items";

        [RelayCommand]
        private Task WithdrawVaultItem(byte slot) => SendCommandAsync($"withdraw {slot}");

        [RelayCommand]
        private void CloseNpcDialog()
        {
            IsNpcDialogOpen = false;
            IsVaultDialog = false;
            NpcDialogItems.Clear();
            NpcDialogOptions.Clear();
        }

        /// <summary>
        /// Opens the NPC popup. A vault (or a chaos/quest dialog) has nothing to sell or buy, so the
        /// shop sections are hidden instead of showing a misleading "Vender (tu inventario)" list.
        /// </summary>
        public void OpenNpcDialog(string title, string subtitle, string hint, bool showSell = true, bool showBuy = true, bool isVault = false)
        {
            Dispatcher.UIThread.InvokeAsync(() =>
            {
                NpcDialogTitle = title;
                NpcDialogSubtitle = subtitle;
                NpcDialogHint = hint;
                IsVaultDialog = isVault;
                NpcDialogItems.Clear();
                NpcDialogOptions.Clear();
                ShowNpcSellSection = showSell;
                ShowNpcBuySection = showBuy;
                if (showSell) BuildNpcSellList();
                else NpcSellItems.Clear();
                IsNpcDialogOpen = true;
            });
        }

        /// <summary>Fills the popup with the merchant's store items.</summary>
        public void SetNpcStoreItems(IEnumerable<(byte Slot, string Name, string Details, byte[] Data)> items)
        {
            Dispatcher.UIThread.InvokeAsync(() =>
            {
                NpcDialogItems.Clear();
                foreach (var (slot, name, details, data) in items)
                {
                    NpcDialogItems.Add(new NpcStoreItemViewModel
                    {
                        Slot = slot,
                        Name = name,
                        Details = details,
                        Icon = GetItemIcon(data).Image,
                    });
                }
            });
        }

        public void SetNpcOptions(IEnumerable<(string Label, string Command)> options)
        {
            Dispatcher.UIThread.InvokeAsync(() =>
            {
                NpcDialogOptions.Clear();
                foreach (var (label, command) in options)
                {
                    NpcDialogOptions.Add(new NpcOptionViewModel { Label = label, Command = command });
                }
            });
        }

        [RelayCommand]
        private Task RunNpcOption(NpcOptionViewModel? option)
            => option == null ? Task.CompletedTask : SendCommandAsync(option.Command);

        [RelayCommand]
        private Task BuyStoreItem(NpcStoreItemViewModel? item)
            => item == null ? Task.CompletedTask : SendCommandAsync($"buy {item.Slot}");

        /// <summary>
        /// Updates the skills display in the UI.
        /// </summary>
        public void UpdateSkillsDisplay()
        {
            Dispatcher.UIThread.InvokeAsync(() =>
            {
                _fillingSkills = true;
                try
                {
                    ushort previous = SelectedSkillOption?.Id ?? SelectedSkillId;

                    SkillItems.Clear();
                    SkillOptions.Clear();
                    SkillOptions.Add(new SkillOptionViewModel { Id = 0, Name = "Ataque básico" });

                    foreach (var skill in _characterState.GetSkills())
                    {
                        var info = SkillDatabase.Get(skill.SkillId);
                        SkillOptions.Add(new SkillOptionViewModel
                        {
                            Id = skill.SkillId,
                            Name = info?.Name ?? $"Skill {skill.SkillId}",
                        });
                        SkillItems.Add(string.Format("{0} — ID {1}, Lvl {2}, Mana {3}", info?.Name ?? "Skill", skill.SkillId, skill.SkillLevel, info?.Mana ?? 0));
                    }

                    if (!SkillItems.Any()) SkillItems.Add("(Sin skills)");

                    // Pre-select a learned skill: the point is to attack with the skill without
                    // having to pick it every time.
                    SelectedSkillOption = SkillOptions.FirstOrDefault(o => o.Id == previous && o.Id != 0)
                        ?? (SkillOptions.Count > 1 ? SkillOptions[1] : SkillOptions[0]);
                }
                finally
                {
                    _fillingSkills = false;
                }

                // The change handler is suppressed while filling, so sync the id (and the client)
                // explicitly: otherwise the combo shows the skill but attacks would use the basic hit.
                ushort chosen = SelectedSkillOption?.Id ?? 0;
                if (SelectedSkillId != chosen)
                {
                    SelectedSkillId = chosen;
                }

                if (chosen != 0 && chosen != _announcedSkillId)
                {
                    _announcedSkillId = chosen;
                    _ = SendCommandAsync($"setskill {chosen}");
                }
            });
        }

        partial void OnSelectedSkillOptionChanged(SkillOptionViewModel? value)
        {
            if (_fillingSkills || value == null) return;
            SelectedSkillId = value.Id;
            OnPropertyChanged(nameof(SelectedSkillName));
            _ = SendCommandAsync($"setskill {value.Id}");
        }

        partial void OnSelectedSkillIdChanged(ushort value)
            => OnPropertyChanged(nameof(SelectedSkillName));

        /// <summary>
        /// Updates the character stats display in the UI.
        /// </summary>
        /// <summary>Loads the map background image for the current map, if one is bundled.</summary>
        private void RefreshMapBackground()
        {
            ushort mapId = _characterState.MapId;
            if (_mapBackgroundMapId == mapId)
            {
                return;
            }

            _mapBackgroundMapId = mapId;

            string? imageName = mapId switch
            {
                0 => "Lorencia",
                2 => "Devias",
                3 => "Noria",
                4 => "LostTower",
                7 => "Atlans",
                10 => "Icarus",
                51 => "Elbeland",
                _ => null,
            };

            if (imageName == null)
            {
                MapBackground = null;
                return;
            }

            try
            {
                using var stream = AssetLoader.Open(new Uri($"avares://MuOnlineConsole/Assets/Maps/{imageName}.webp"));
                MapBackground = new Bitmap(stream);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not load the map background for map {MapId}.", mapId);
                MapBackground = null;
            }
        }

        /// <summary>
        /// Builds a semi-transparent bitmap with the blocked cells of the current map,
        /// so the map view shows walls and not just the object dots.
        /// </summary>
        private void RefreshTerrainOverlay()
        {
            ushort mapId = _characterState.MapId;
            if (_terrainOverlayMapId == mapId)
            {
                return;
            }

            _terrainOverlayMapId = mapId;

            try
            {
                string path = Path.Combine(AppContext.BaseDirectory, "maps", $"{mapId}.att");
                var terrain = TerrainMap.TryLoad(path);
                if (terrain == null)
                {
                    TerrainOverlay = null;
                    return;
                }

                var bitmap = new WriteableBitmap(new PixelSize(256, 256), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
                var buffer = new byte[256 * 256 * 4];

                var learned = _client?.GetLearnedCollisions(mapId)?.ToHashSet() ?? new HashSet<(int X, int Y)>();

                // Keep learned detections separate so they can be drawn in dark orange; static
                // terrain walls stay red.
                var learnedBlocked = new bool[256 * 256];
                var blocked = new bool[256 * 256];
                for (int y = 0; y < 256; y++)
                {
                    for (int x = 0; x < 256; x++)
                    {
                        int i = (y * 256) + x;
                        learnedBlocked[i] = learned.Contains((x, y));
                        blocked[i] = !terrain.IsWalkable(x, y) || learnedBlocked[i];
                    }
                }

                // Close small pockets fully surrounded by walls relative to the player (e.g. the
                // gaps that remain inside a market stall or a planter). Big disconnected regions
                // are left alone so the overlay doesn't paint whole buildings.
                var reachable = new bool[256 * 256];
                var queue = new Queue<int>();
                int seedX = _characterState.PositionX;
                int seedY = _characterState.PositionY;
                int seed = (seedY * 256) + seedX;
                if (seed >= 0 && seed < blocked.Length && !blocked[seed])
                {
                    reachable[seed] = true;
                    queue.Enqueue(seed);
                }

                while (queue.Count > 0)
                {
                    int cell = queue.Dequeue();
                    int cx = cell % 256;
                    int cy = cell / 256;
                    foreach (var (dx, dy) in new[] { (1, 0), (-1, 0), (0, 1), (0, -1) })
                    {
                        int nx = cx + dx;
                        int ny = cy + dy;
                        if (nx < 0 || ny < 0 || nx >= 256 || ny >= 256) continue;
                        int n = (ny * 256) + nx;
                        if (blocked[n] || reachable[n]) continue;
                        reachable[n] = true;
                        queue.Enqueue(n);
                    }
                }

                // Flood fill the unreachable walkable cells into components; only small ones are
                // objectively "inside" an obstacle (closing the gaps seen under stalls).
                var visitedHole = new bool[256 * 256];
                for (int cell = 0; cell < blocked.Length; cell++)
                {
                    if (blocked[cell] || reachable[cell] || visitedHole[cell]) continue;

                    var hole = new List<int>();
                    var holeQueue = new Queue<int>();
                    holeQueue.Enqueue(cell);
                    visitedHole[cell] = true;
                    while (holeQueue.Count > 0 && hole.Count <= 128)
                    {
                        int c = holeQueue.Dequeue();
                        hole.Add(c);
                        int cx = c % 256;
                        int cy = c / 256;
                        foreach (var (dx, dy) in new[] { (1, 0), (-1, 0), (0, 1), (0, -1) })
                        {
                            int nx = cx + dx;
                            int ny = cy + dy;
                            if (nx < 0 || ny < 0 || nx >= 256 || ny >= 256) continue;
                            int n = (ny * 256) + nx;
                            if (blocked[n] || reachable[n] || visitedHole[n]) continue;
                            visitedHole[n] = true;
                            holeQueue.Enqueue(n);
                        }
                    }

                    if (hole.Count <= 128)
                    {
                        foreach (int c in hole) blocked[c] = true;
                    }
                }

                for (int y = 0; y < 256; y++)
                {
                    // Server Y grows upwards; the image is north-up, so flip when painting.
                    int row = MaxMapCoordinate - y;
                    for (int x = 0; x < 256; x++)
                    {
                        if (!blocked[(y * 256) + x])
                        {
                            continue;
                        }

                        int index = ((row * 256) + x) * 4;
                        if (learnedBlocked[(y * 256) + x])
                        {
                            // Dark orange: runtime detection (can be erased with the eraser).
                            buffer[index] = 0x1E;     // B
                            buffer[index + 1] = 0x69; // G
                            buffer[index + 2] = 0xD2; // R
                        }
                        else
                        {
                            // Red: static server terrain wall.
                            buffer[index] = 0x35;     // B
                            buffer[index + 1] = 0x35; // G
                            buffer[index + 2] = 0xC8; // R
                        }

                        buffer[index + 3] = 0xFF; // A
                    }
                }

                using (var framebuffer = bitmap.Lock())
                {
                    for (int row = 0; row < 256; row++)
                    {
                        Marshal.Copy(buffer, row * 256 * 4, framebuffer.Address + (row * framebuffer.RowBytes), 256 * 4);
                    }
                }

                TerrainOverlay = bitmap;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not build the terrain overlay for map {MapId}.", mapId);
                TerrainOverlay = null;
            }
        }

        // --- Modification of the UpdateStatsDisplay Method ---
        public void UpdateStatsDisplay()
        {
            Dispatcher.UIThread.InvokeAsync(() =>
            {
                RefreshMapBackground();
                RefreshTerrainOverlay();

                // Update list for the Stats tab (remains unchanged)
                CharacterStatsList.Clear();
                if (IsInGame)
                {
                    var stats = _characterState.GetFormattedStatsList();
                    foreach (var stat in stats)
                    {
                        CharacterStatsList.Add(stat);
                    }
                }

                // !! IMPORTANT !!: Notify UI about the change of ALL properties used in the side panel
                OnPropertyChanged(nameof(CharacterInfo));
                OnPropertyChanged(nameof(WindowTitle));
                // OnPropertyChanged(nameof(CharacterStatsDisplay)); // No longer needed for the side panel

                // Notifications for new side panel properties
                OnPropertyChanged(nameof(CharHealthDisplay));
                OnPropertyChanged(nameof(CharHealthPercentage));
                OnPropertyChanged(nameof(CharManaDisplay));
                OnPropertyChanged(nameof(CharManaPercentage));
                OnPropertyChanged(nameof(CharExperienceDisplay));
                OnPropertyChanged(nameof(CharExperiencePercentage));
                OnPropertyChanged(nameof(CharLevelDisplay));
                OnPropertyChanged(nameof(CharStrength));
                OnPropertyChanged(nameof(CharAgility));
                OnPropertyChanged(nameof(CharVitality));
                OnPropertyChanged(nameof(CharEnergy));
                OnPropertyChanged(nameof(CharCommand));
                OnPropertyChanged(nameof(CharShieldDisplay));
                OnPropertyChanged(nameof(CharAbilityDisplay));
            });
        }

        /// <summary>
        /// Adds or updates a map object on the map display.
        /// </summary>
        /// <param name="scopeObject">The scope object to add or update.</param>
        public void AddOrUpdateMapObject(ScopeObject scopeObject)
        {
            if (scopeObject == null) return;

            _logger.LogDebug("--> VM.AddOrUpdate: Received ScopeObject ID={Id:X4}, Type={Type}, OriginalPos=({X},{Y}). Current MapScale={Scale:F2}",
                scopeObject.Id, scopeObject.ObjectType, scopeObject.PositionX, scopeObject.PositionY, MapScale);

            Dispatcher.UIThread.InvokeAsync(() =>
            {
                bool isSelf = scopeObject.Id == _characterState.Id;
                if (_mapObjectDictionary.TryGetValue(scopeObject.Id, out var existingMapObject))
                {
                    existingMapObject.UpdatePosition(scopeObject.PositionX, scopeObject.PositionY, MapScale);
                    if (isSelf) RaiseMapCenterRequested();
                }
                else
                {
                    var newMapObject = CreateMapObjectViewModel(scopeObject);
                    if (newMapObject != null)
                    {
                        newMapObject.UpdatePosition(scopeObject.PositionX, scopeObject.PositionY, MapScale);
                        if (_mapObjectDictionary.TryAdd(scopeObject.Id, newMapObject))
                        {
                            MapObjects.Add(newMapObject);
                            if (isSelf) RaiseMapCenterRequested();
                        }
                        else
                        {
                            _logger.LogWarning("    -> Failed to add MapObjectViewModel ID={Id:X4} to dictionary (already exists?).", scopeObject.Id);
                        }
                    }
                    else
                    {
                        _logger.LogWarning("    -> Failed to create MapObjectViewModel for ID={Id:X4}", scopeObject.Id);
                    }
                }
            });
        }

        partial void OnInventoryScaleChanged(double value)
        {
            OnPropertyChanged(nameof(InventoryScaleDisplay));
            _settings.InventoryScale = value;
        }

        partial void OnMapScaleChanged(double oldValue, double newValue)
        {
            OnPropertyChanged(nameof(MapWidth));
            OnPropertyChanged(nameof(MapHeight));
            int step = ComputeGridStep(newValue);
            _mapGridBrush = BuildMapGridBrush(newValue, step);
            OnPropertyChanged(nameof(MapGridBrush));
            UpdateAllMapObjectScales();
        }

        private IBrush _mapGridBrush = BuildMapGridBrush(2.1, 10);

        /// <summary>Grid brush. One line every <see cref="MapGridStep"/> tiles.</summary>
        public IBrush MapGridBrush => _mapGridBrush;

        [ObservableProperty] private int _mapGridStep = 10;
        public ObservableCollection<MapRulerTickViewModel> MapTopRuler { get; } = new();
        public ObservableCollection<MapRulerTickViewModel> MapLeftRuler { get; } = new();

        /// <summary>Picks the smallest step that leaves enough pixels between labels.</summary>
        private static int ComputeGridStep(double scale)
        {
            foreach (int candidate in new[] { 1, 2, 5, 10, 20, 50, 100 })
            {
                if (scale * candidate >= 36) return candidate;
            }

            return 100;
        }

        /// <summary>
        /// Rebuilds the viewport rulers for the visible range. Positions are in viewport pixels, so
        /// they stay fixed on screen and follow the zoom/scroll (unlike ticks inside the map).
        /// </summary>
        public void UpdateMapRulers(double offsetX, double offsetY, double viewportWidth, double viewportHeight)
        {
            if (viewportWidth <= 1 || viewportHeight <= 1 || MapScale <= 0.01) return;

            double scale = MapScale;
            int step = ComputeGridStep(scale);
            MapGridStep = step;

            int firstX = Math.Max(0, (int)Math.Floor(offsetX / scale / step) * step);
            int lastX = Math.Min(255, (int)Math.Ceiling((offsetX + viewportWidth) / scale));
            MapTopRuler.Clear();
            for (int x = firstX; x <= lastX; x += step)
            {
                MapTopRuler.Add(new MapRulerTickViewModel { Pixel = 2 + (x * scale) - offsetX, Label = x.ToString() });
            }

            int firstRow = Math.Max(0, (int)Math.Floor(offsetY / scale / step) * step);
            int lastRow = Math.Min(255, (int)Math.Ceiling((offsetY + viewportHeight) / scale));
            MapLeftRuler.Clear();
            for (int row = firstRow; row <= lastRow; row += step)
            {
                int gameY = 255 - row;
                MapLeftRuler.Add(new MapRulerTickViewModel { Pixel = 2 + (row * scale) - offsetY, Label = gameY.ToString() });
            }
        }

        private static IBrush BuildMapGridBrush(double scale, int step)
        {
            double cell = Math.Max(8.0, scale * step);
            var group = new DrawingGroup();
            group.Children.Add(new GeometryDrawing
            {
                Brush = Brushes.Transparent,
                Geometry = new RectangleGeometry(new Rect(0, 0, cell, cell))
            });
            group.Children.Add(new GeometryDrawing
            {
                Pen = new Pen(new SolidColorBrush(Color.Parse("#50FFD24A")), 0.6),
                Geometry = new GeometryGroup
                {
                    Children =
                    {
                        new LineGeometry(new Point(0, 0), new Point(cell, 0)),
                        new LineGeometry(new Point(0, 0), new Point(0, cell))
                    }
                }
            });

            return new DrawingBrush(group)
            {
                TileMode = TileMode.Tile,
                Stretch = Stretch.None,
                DestinationRect = new RelativeRect(0, 0, cell, cell, RelativeUnit.Absolute)
            };
        }

        /// <summary>
        /// Updates the size of the map container and recalculates the scale.
        /// </summary>
        /// <param name="newSize">The new size of the map container.</param>
        public void UpdateMapContainerSize(Size newSize)
        {
            if (_currentMapContainerSize != newSize && newSize.Width > 1 && newSize.Height > 1)
            {
                _logger.LogDebug("Updating MapContainerSize from {OldSize} to {NewSize}", _currentMapContainerSize, newSize);
                _currentMapContainerSize = newSize;
                if (UserZoomedMap)
                {
                    RaiseMapCenterRequested();
                }
                else
                {
                    RecalculateScaleOnly();
                }
            }
        }

        /// <summary>
        /// Recalculates the map scale based on the current container size.
        /// </summary>
        private void RecalculateScaleOnly()
        {
            const double mapSizeInTiles = 256.0;
            if (_currentMapContainerSize.Width <= 1 || _currentMapContainerSize.Height <= 1 || mapSizeInTiles <= 0) { return; }
            double scaleX = _currentMapContainerSize.Width / mapSizeInTiles;
            double scaleY = _currentMapContainerSize.Height / mapSizeInTiles;
            double bestFitScale = Math.Max(MinMapScale, Math.Min(scaleX, scaleY));
            if (Math.Abs(MapScale - bestFitScale) > 0.01) { MapScale = bestFitScale; }
            else { _logger.LogTrace("Skipping MapScale update, change too small."); }
        }

        /// <summary>
        /// Asks the view to center the map on the player. The view ignores it while the user is
        /// panning, unless the player left the visible area.
        /// </summary>
        private void RaiseMapCenterRequested()
        {
            // Always derive from the current tile and scale: the cached MapObject position can be
            // one frame behind right after a zoom.
            MapCenterRequested?.Invoke(this, PlayerMapPoint);
        }

        /// <summary>
        /// Removes a map object from the display.
        /// </summary>
        /// <param name="maskedId">The masked ID of the object to remove.</param>
        public void RemoveMapObject(ushort maskedId)
        {
            Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (_mapObjectDictionary.TryRemove(maskedId, out var mapObjectToRemove))
                {
                    MapObjects.Remove(mapObjectToRemove);
                }
            });
        }

        /// <summary>
        /// Updates the position of a map object on the display.
        /// </summary>
        /// <param name="maskedId">The masked ID of the object.</param>
        /// <param name="x">The new X coordinate.</param>
        /// <param name="y">The new Y coordinate.</param>
        public void UpdateMapObjectPosition(ushort maskedId, byte x, byte y)
        {
            _logger.LogDebug("--> VM.UpdatePosition: Received ID={Id:X4}, NewPos=({X},{Y}). Current MapScale={Scale:F2}",
                maskedId, x, y, MapScale);

            Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (_mapObjectDictionary.TryGetValue(maskedId, out var mapObject))
                {
                    mapObject.UpdatePosition(x, y, MapScale);
                    if (maskedId == _characterState.Id) { RaiseMapCenterRequested(); }
                }
                else
                {
                    _logger.LogWarning("    -> MapObjectViewModel not found for ID {Id:X4} during position update.", maskedId);
                }
            });
        }

        /// <summary>
        /// Clears all map objects from the display. Optionally keeps the player object.
        /// </summary>
        /// <param name="clearSelf">If true, also removes the player object.</param>
        public void ClearMapObjects(bool clearSelf = false)
        {
            Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (clearSelf || _characterState.Id == 0xFFFF)
                {
                    MapObjects.Clear();
                    _mapObjectDictionary.Clear();
                }
                else
                {
                    if (_mapObjectDictionary.TryGetValue(_characterState.Id, out var self))
                    {
                        MapObjects.Clear();
                        _mapObjectDictionary.Clear();
                        MapObjects.Add(self);
                        _mapObjectDictionary.TryAdd(self.Id, self);
                    }
                    else
                    {
                        MapObjects.Clear();
                        _mapObjectDictionary.Clear();
                    }
                }
            });
        }

        /// <summary>
        /// Creates a MapObjectViewModel from a ScopeObject.
        /// </summary>
        /// <param name="scopeObject">The scope object.</param>
        /// <returns>A new MapObjectViewModel or null if the type is unknown.</returns>
        private MapObjectViewModel? CreateMapObjectViewModel(ScopeObject scopeObject)
        {
            string toolTipBase = "";
            IBrush color = Brushes.Gray;
            MapObjectType mapType = MapObjectType.Unknown;
            double size = 5;

            switch (scopeObject)
            {
                case PlayerScopeObject p:
                    if (p.Id == _characterState.Id)
                    {
                        mapType = MapObjectType.PlayerSelf; color = Brushes.Yellow; size = 9; toolTipBase = $"You ({p.Name})";
                    }
                    else if (_characterState.IsPartyMember(p.Name))
                    {
                        mapType = MapObjectType.PlayerOther; color = Brushes.DodgerBlue; size = 7; toolTipBase = $"Party ({p.Name})";
                    }
                    else
                    {
                        mapType = MapObjectType.PlayerOther; color = Brushes.White; toolTipBase = $"Player ({p.Name})";
                    }
                    break;
                case NpcScopeObject n:
                    // Same palette as the Scope tab: merchants gold, NPCs green, monsters red.
                    if (NpcDatabase.IsNpc(n.TypeNumber))
                    {
                        bool merchant = NpcDatabase.IsMerchant(n.TypeNumber);
                        mapType = MapObjectType.NpcQuest;
                        color = merchant ? Brushes.Gold : Brushes.LightGreen;
                        size = merchant ? 6 : 5;
                        toolTipBase = NpcDatabase.GetNpcName(n.TypeNumber) + (merchant ? " (mercader)" : string.Empty);
                    }
                    else
                    {
                        mapType = MapObjectType.MonsterNormal;
                        color = Brushes.OrangeRed;
                        size = 6;
                        toolTipBase = NpcDatabase.GetNpcName(n.TypeNumber);
                    }
                    break;
                case ItemScopeObject i:
                    mapType = MapObjectType.Item; color = Brushes.Cyan; toolTipBase = i.ItemDescription; size = 3;
                    break;
                case MoneyScopeObject m:
                    mapType = MapObjectType.Money; color = Brushes.Gold; toolTipBase = $"Zen ({m.Amount})"; size = 3;
                    break;
                default:
                    _logger.LogWarning("Unknown scope object type for map: {Type}", scopeObject.GetType().Name);
                    return null;
            }

            var viewModel = new MapObjectViewModel(
                id: scopeObject.Id,
                rawId: scopeObject.RawId,
                objectType: mapType,
                initialX: scopeObject.PositionX,
                initialY: scopeObject.PositionY
            );

            viewModel.Color = color;
            viewModel.Size = size;
            viewModel.OwnerName = (scopeObject as PlayerScopeObject)?.Name;
            viewModel.ToolTipText = $"{toolTipBase} @ ({scopeObject.PositionX},{scopeObject.PositionY})";

            viewModel.MapX = scopeObject.PositionX * MapScale;
            viewModel.MapY = (MaxMapCoordinate - scopeObject.PositionY) * MapScale;

            return viewModel;
        }

        private readonly Dictionary<string, ushort> _partyMarkerIds = new(StringComparer.OrdinalIgnoreCase);
        private ushort _nextPartyMarkerId = 0xE000;

        /// <summary>
        /// Adds/updates/removes blue markers for party members, using the coordinates from the
        /// party list (works even when the member is outside the current scope).
        /// </summary>
        public void SyncPartyMarkers(IReadOnlyCollection<CharacterState.PartyMemberInfo> members)
        {
            Dispatcher.UIThread.InvokeAsync(() =>
            {
                var present = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                foreach (var m in members)
                {
                    if (m.MapId != _characterState.MapId) continue;
                    if (string.Equals(m.Name, _characterState.Name, StringComparison.OrdinalIgnoreCase)) continue;

                    // If the player is in scope, the scope marker is used (and colored as party).
                    bool inScope = _mapObjectDictionary.Values.Any(o =>
                        o.ObjectType == MapObjectType.PlayerOther &&
                        string.Equals(o.OwnerName, m.Name, StringComparison.OrdinalIgnoreCase));
                    if (inScope) continue;

                    present.Add(m.Name);
                    if (!_partyMarkerIds.TryGetValue(m.Name, out ushort id))
                    {
                        id = _nextPartyMarkerId++;
                        _partyMarkerIds[m.Name] = id;
                    }

                    if (_mapObjectDictionary.TryGetValue(id, out var marker))
                    {
                        marker.UpdatePosition(m.X, m.Y, MapScale);
                        marker.ToolTipText = $"Party: {m.Name} @ ({m.X},{m.Y})";
                    }
                    else
                    {
                        var newMarker = new MapObjectViewModel(id, id, MapObjectType.PlayerOther, m.X, m.Y)
                        {
                            OwnerName = m.Name,
                            Color = Brushes.DodgerBlue,
                            Size = 7,
                            ToolTipText = $"Party: {m.Name} @ ({m.X},{m.Y})"
                        };
                        newMarker.UpdatePosition(m.X, m.Y, MapScale);
                        if (_mapObjectDictionary.TryAdd(id, newMarker))
                        {
                            MapObjects.Add(newMarker);
                        }
                    }
                }

                foreach (var name in _partyMarkerIds.Keys.ToList())
                {
                    if (present.Contains(name)) continue;
                    if (_partyMarkerIds.TryGetValue(name, out ushort id) && _mapObjectDictionary.TryRemove(id, out var stale))
                    {
                        MapObjects.Remove(stale);
                    }
                    _partyMarkerIds.Remove(name);
                }
            });
        }

        /// <summary>
        /// Updates the scale for all map object view models.
        /// </summary>
        private void UpdateAllMapObjectScales()
        {
            _logger.LogDebug("Updating all map object scales to: {NewScale:F2}", MapScale);
            foreach (var mapObj in _mapObjectDictionary.Values)
            {
                mapObj.UpdateScale(MapScale);
            }
        }

        // --- Commands for UI interaction ---

        /// <summary>Dynamic (continuous) map zoom used by the wheel/pinch gesture.</summary>
        public void ZoomMapBy(double factor)
        {
            if (factor <= 0 || double.IsNaN(factor)) return;
            if (!Dispatcher.UIThread.CheckAccess())
            {
                Dispatcher.UIThread.Post(() => ZoomMapBy(factor));
                return;
            }

            UserZoomedMap = true;
            MapScale = Math.Clamp(MapScale * factor, MinMapScale, MaxMapScale);
            _logger.LogInformation("MAPZOOM dynamic x{Factor:F3} -> {Scale:F2}", factor, MapScale);
        }

        /// <summary>Dynamic (continuous) inventory zoom used by the wheel/pinch gesture.</summary>
        public void ZoomInventoryBy(double factor)
        {
            if (factor <= 0 || double.IsNaN(factor)) return;
            InventoryScale = Math.Clamp(InventoryScale * factor, 0.5, 3.0);
        }

        [RelayCommand]
        private void ZoomInMap()
        {
            UserZoomedMap = true;
            MapScale = Math.Min(MapScale * ScaleStep, MaxMapScale);
            _logger.LogInformation("MAPZOOM in -> {Scale:F2}", MapScale);
            AddLogMessage($"Map zoomed in (Scale: {MapScale:F1})", LogLevel.Debug);
        }

        [RelayCommand]
        private void ZoomOutMap()
        {
            UserZoomedMap = true;
            MapScale = Math.Max(MapScale / ScaleStep, MinMapScale);
            _logger.LogInformation("MAPZOOM out -> {Scale:F2}", MapScale);
            AddLogMessage($"Map zoomed out (Scale: {MapScale:F1})", LogLevel.Debug);
        }

        [RelayCommand(CanExecute = nameof(CanConnectServer))]
        private async Task ConnectServer()
        {
            AddLogMessage("Attempting to connect to Connect Server...");
            if (_client != null) await _client.ConnectToConnectServerAsync();
            else AddLogMessage("Client not initialized.", LogLevel.Error);
        }

        [RelayCommand(CanExecute = nameof(CanRefreshServers))]
        private async Task RefreshServers()
        {
            AddLogMessage("Refreshing server list...");
            if (_client != null) await _client.RequestServerList();
            else AddLogMessage("Client not initialized.", LogLevel.Error);
        }

        [RelayCommand(CanExecute = nameof(CanConnectGameServer))]
        private async Task ConnectGameServer()
        {
            if (SelectedServer != null)
            {
                AddLogMessage($"Connecting to Game Server ID {SelectedServer.ServerId}...");
                if (_client != null) await _client.HandleServerSelectionAsync(SelectedServer.ServerId);
                else AddLogMessage("Client not initialized.", LogLevel.Error);
            }
            else { AddLogMessage("No server selected.", LogLevel.Warning); }
        }

        [RelayCommand(CanExecute = nameof(CanSelectCharacter))]
        private async Task SelectCharacter()
        {
            if (SelectedCharacter != null)
            {
                AddLogMessage($"Selecting character: {SelectedCharacter.Name}...", LogLevel.Information);
                if (_client != null)
                {
                    await _client.ProcessCommandAsync($"select {SelectedCharacter.Name}");
                }
                else AddLogMessage("Client not initialized.", LogLevel.Error);
            }
            else { AddLogMessage("No character selected.", LogLevel.Warning); }
        }

        [RelayCommand(CanExecute = nameof(IsInGame))]
        private async Task PickupNearest()
        {
            AddLogMessage("Attempting to pick up nearest item...", LogLevel.Information);
            if (_client != null)
            {
                await _client.ProcessCommandAsync("pickup near");
            }
            else
            {
                AddLogMessage("Client not initialized.", LogLevel.Error);
            }
        }

        [RelayCommand(CanExecute = nameof(IsInGame))]
        private void ShowStats()
        {
            AddLogMessage("--- Character Stats ---", LogLevel.Information);
            AddLogMessage(_characterState.GetStatsDisplay(), LogLevel.Information);
            AddLogMessage("-----------------------", LogLevel.Information);

            UpdateStatsDisplay();
        }

        [RelayCommand(CanExecute = nameof(IsInGame))]
        private void ShowInventory()
        {
            AddLogMessage("--- Inventory ---", LogLevel.Information);
            AddLogMessage(_characterState.GetInventoryDisplay(), LogLevel.Information);
            AddLogMessage("-----------------", LogLevel.Information);

            UpdateInventoryDisplay();
        }

        [RelayCommand(CanExecute = nameof(IsInGame))]
        private void ShowSkills()
        {
            AddLogMessage("--- Skill List ---", LogLevel.Information);
            AddLogMessage(_characterState.GetSkillListDisplay(), LogLevel.Information);
            AddLogMessage("------------------", LogLevel.Information);

            UpdateSkillsDisplay();
        }

        // --- Map interaction & helper mode ---

        public string SelectedSkillName => SelectedSkillId == 0 ? "Ataque básico" : SkillDatabase.GetName(SelectedSkillId);

        [ObservableProperty] private ushort _selectedSkillId;
        [ObservableProperty] private int _combatHits;
        [ObservableProperty] private string _combatStatus = "Sin objetivo";
        [ObservableProperty] private ObservableCollection<string> _combatLog = new();

        [ObservableProperty] private double _inventoryScale = 1.0;
        [ObservableProperty] private bool _userZoomedMap;

        public string InventoryScaleDisplay => $"{InventoryScale * 100:0}%";
        [ObservableProperty] private string _lastDamageText = "-";
        [ObservableProperty] private string _lastReceivedText = "-";

        [ObservableProperty] private bool _helperEnabled;
        [ObservableProperty] private bool _showWalls = true;

        [RelayCommand]
        private Task StopAll() => SendCommandAsync("stop");

        [RelayCommand]
        private void ToggleWalls()
        {
            ShowWalls = !ShowWalls;
            AddLogMessage($"🧱 Paredes en el mapa: {(ShowWalls ? "on" : "off")}.", LogLevel.Information);
        }

        [ObservableProperty] private bool _helperAttack = true;
        [ObservableProperty] private bool _helperPickup = true;
        [ObservableProperty] private bool _helperPotion = true;
        [ObservableProperty] private bool _helperRoam = true;

        /// <summary>
        /// Converts a click on the map (pixel coordinates relative to the map canvas) into a tile
        /// and asks the client to walk there (or attack the monster under the click).
        /// </summary>
        public void HandleMapClick(double pixelX, double pixelY)
        {
            if (_client == null || !_characterState.IsInGame) return;
            double scale = MapScale;
            if (scale <= 0.01) return;

            int tileX = (int)Math.Round(pixelX / scale);
            int tileY = MaxMapCoordinate - (int)Math.Round(pixelY / scale);
            if (tileX < 0 || tileY < 0 || tileX > 255 || tileY > 255)
            {
                _logger.LogDebug("Map click outside bounds: pixel=({X:F1},{Y:F1}) tile=({TX},{TY})", pixelX, pixelY, tileX, tileY);
                return;
            }

            _logger.LogInformation("🖱️ Map click pixel=({PX:F1},{PY:F1}) -> tile=({TX},{TY})", pixelX, pixelY, tileX, tileY);
            _ = _client.MapClickAsync((byte)tileX, (byte)tileY);
        }

        /// <summary>Drops an inventory item on the map at the given pixel position.</summary>
        public void DropItemOnMap(byte slot, double pixelX, double pixelY)
        {
            if (_client == null || !_characterState.IsInGame) return;
            double scale = MapScale;
            if (scale <= 0.01) return;

            int tileX = (int)Math.Round(pixelX / scale);
            int tileY = MaxMapCoordinate - (int)Math.Round(pixelY / scale);
            if (tileX < 0 || tileY < 0 || tileX > 255 || tileY > 255) return;

            _ = _client.ProcessCommandAsync($"drop {slot} {tileX} {tileY}");
        }

        /// <summary>Called by the packet handler when the server reports damage.</summary>
        public void ReportDamage(ushort objectId, ushort damage, byte kind)
        {
            Dispatcher.UIThread.InvokeAsync(() =>
            {
                bool isSelf = objectId == _characterState.Id;
                string target = _mapObjectDictionary.TryGetValue(objectId, out var obj)
                    ? (obj.OwnerName ?? obj.ToolTipText)
                    : objectId.ToString("X4");

                if (isSelf)
                {
                    LastReceivedText = damage > 0 ? damage.ToString() : "miss";
                    CombatStatus = damage > 0 ? $"Recibís {damage}" : "Te pegan (0)";
                }
                else
                {
                    LastDamageText = damage > 0 ? damage.ToString() : "miss";
                    CombatStatus = damage > 0 ? $"Golpeás {damage} a {target}" : $"Fallas a {target}";
                    if (damage > 0) CombatHits++;
                }

                CombatLog.Add($"{DateTime.Now:HH:mm:ss} {CombatStatus}");
                while (CombatLog.Count > 8) CombatLog.RemoveAt(0);
            });
        }

        public void SetCombatTarget(string label)
        {
            Dispatcher.UIThread.InvokeAsync(() => CombatStatus = label);
        }

        [RelayCommand]
        private void ZoomInventoryIn() => InventoryScale = Math.Min(3.0, Math.Round(InventoryScale + 0.15, 2));

        [RelayCommand]
        private void ZoomInventoryOut() => InventoryScale = Math.Max(0.5, Math.Round(InventoryScale - 0.15, 2));

        [RelayCommand]
        private void ResetInventoryZoom() => InventoryScale = 1.0;

        [RelayCommand]
        private void ResetMapZoom()
        {
            UserZoomedMap = false;
            RecalculateScaleOnly();
        }

        [RelayCommand]
        private Task ScopeInteract()
        {
            var row = SelectedScopeItem;
            return row == null ? Task.CompletedTask : ActivateScopeItem(row);
        }

        /// <summary>
        /// Runs the action that corresponds to the clicked scope object: items are picked up,
        /// monsters are attacked (walking into range), NPCs are talked to and players are followed.
        /// </summary>
        public Task ActivateScopeItem(ScopeItemViewModel row)
        {
            SelectedScopeItem = row;
            AddLogMessage($"🎯 {row.Kind}: {row.Name} ({row.X},{row.Y})", LogLevel.Information);

            if (row.IsItem || row.IsMoney) return SendCommandAsync($"pickup {row.RawId}");
            if (row.IsMonster) return SendCommandAsync($"engage {row.Id}");
            if (row.IsNpc) return SendCommandAsync($"talk {row.Id}");

            var player = _scopeManager.GetScopeItems(ScopeObjectType.Player)
                .OfType<PlayerScopeObject>()
                .FirstOrDefault(p => p.Id == row.Id);
            if (player != null && !string.Equals(player.Name, _characterState.Name, StringComparison.OrdinalIgnoreCase))
            {
                return SendCommandAsync($"follow {player.Name}");
            }

            return SendCommandAsync($"walkto {row.X} {row.Y}");
        }

        [RelayCommand]
        private Task ScopePickup() => SendCommandAsync("pickup near");

        [RelayCommand]
        private Task ScopeAttack()
        {
            var row = SelectedScopeItem;
            return row != null && row.IsMonster
                ? SendCommandAsync($"engage {row.Id}")
                : SendCommandAsync("engagenear");
        }

        [RelayCommand]
        private Task ScopeTalk() => SendCommandAsync("talk near");

        [RelayCommand]
        private async Task ToggleHelper()
        {
            HelperEnabled = !HelperEnabled;
            if (_client != null)
            {
                await _client.ProcessCommandAsync(HelperEnabled ? "farm" : "stopfarm");
            }
            AddLogMessage(HelperEnabled ? "🤖 Helper enabled." : "🤖 Helper disabled.", LogLevel.Information);
        }

        [RelayCommand]
        private void ToggleHelperAttack()
        {
            HelperAttack = !HelperAttack;
            AddLogMessage($"🤖 Helper attack: {(HelperAttack ? "on" : "off")}.", LogLevel.Information);
        }

        [RelayCommand]
        private void ToggleHelperPickup()
        {
            HelperPickup = !HelperPickup;
            AddLogMessage($"🤖 Helper pickup: {(HelperPickup ? "on" : "off")}.", LogLevel.Information);
        }

        [RelayCommand]
        private void ToggleHelperPotion()
        {
            HelperPotion = !HelperPotion;
            AddLogMessage($"🤖 Helper potions: {(HelperPotion ? "on" : "off")}.", LogLevel.Information);
        }

        [RelayCommand]
        private void ToggleHelperRoam()
        {
            HelperRoam = !HelperRoam;
            AddLogMessage($"🤖 Helper roam: {(HelperRoam ? "on" : "off")}.", LogLevel.Information);
        }

        [RelayCommand]
        private Task AddStrength() => SendCommandAsync("say /addstr 1");

        [RelayCommand]
        private Task AddAgility() => SendCommandAsync("say /addagi 1");

        [RelayCommand]
        private Task AddVitality() => SendCommandAsync("say /addvit 1");

        [RelayCommand]
        private Task AddEnergy() => SendCommandAsync("say /addene 1");

        /// <summary>Sends a raw client command (used by UI item interactions).</summary>
        public Task SendCommandAsync(string command)
        {
            if (_client == null)
            {
                AddLogMessage("Client not initialized.", LogLevel.Error);
                return Task.CompletedTask;
            }
            AddLogMessage($"CMD> {command}");
            return _client.ProcessCommandAsync(command);
        }

        [RelayCommand]
        private async Task SendChat()
        {
            string text = ChatInput?.Trim() ?? string.Empty;
            if (text.Length == 0 || _client == null)
            {
                return;
            }

            AddLogMessage($"[You]: {text}");
            await _client.ProcessCommandAsync($"say {text}");
            ChatInput = string.Empty;
        }

        [RelayCommand]
        private void ToggleHelp() => ShowHelp = !ShowHelp;

        [RelayCommand]
        private async Task SendInput(string? inputText)
        {
            if (!string.IsNullOrWhiteSpace(inputText))
            {
                if (inputText.Trim().Equals("help", StringComparison.OrdinalIgnoreCase))
                {
                    ShowHelp = true;
                    AddLogMessage(CommandsHelp);
                    InputText = string.Empty;
                    return;
                }

                AddLogMessage($"CMD> {inputText}");
                if (_client != null)
                {
                    await _client.ProcessCommandAsync(inputText);
                }
                else AddLogMessage("Client not initialized.", LogLevel.Error);
                InputText = string.Empty;
            }
        }
    }
}