using System.Buffers;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using MUnique.OpenMU.Network.Packets;
using MUnique.OpenMU.Network.Packets.ClientToServer; // Potrzebne dla PacketBuilder
using MUnique.OpenMU.Network.Packets.ConnectServer;
using MUnique.OpenMU.Network.SimpleModulus;
using MUnique.OpenMU.Network.Xor;
using MuOnlineConsole.Configuration;
using MuOnlineConsole.Core.Models;
using MuOnlineConsole.Core.Utilities;
using MuOnlineConsole.GUI.ViewModels; // Dodano using dla ViewModelu
using MuOnlineConsole.Networking;
using MuOnlineConsole.Networking.PacketHandling;
using MuOnlineConsole.Networking.Services;
using MUnique.OpenMU.Network; // Dla IConnection

// Upewnij się, że ta przestrzeń nazw jest poprawna i zawiera definicje enumów
namespace MuOnlineConsole.Client
{
    public sealed class SimpleLoginClient : IAsyncDisposable
    {
        private static readonly SimpleModulusKeys EncryptKeys = PipelinedSimpleModulusEncryptor.DefaultClientKey;
        private static readonly SimpleModulusKeys DecryptKeys = PipelinedSimpleModulusDecryptor.DefaultClientKey;
        private static readonly byte[] Xor3Keys = DefaultKeys.Xor3Keys;

        private readonly ILogger<SimpleLoginClient> _logger;
        private readonly ILoggerFactory _loggerFactory;
        private readonly ConnectionManager _connectionManager;
        private readonly LoginService _loginService;
        private readonly CharacterService _characterService;
        private readonly ConnectServerService _connectServerService;
        private readonly PacketRouter _packetRouter;
        private readonly MuOnlineSettings _settings;
        private readonly CharacterState _characterState;
        private readonly ScopeManager _scopeManager;
        private readonly MainWindowViewModel _viewModel;

        private ClientConnectionState _currentState = ClientConnectionState.Initial;
        private List<ServerInfo> _serverList = new();
        private List<(string Name, CharacterClassNumber Class)>? _pendingCharacterSelection = null;
        private volatile bool _isWalking = false;
        private volatile bool _cancelMovement;
        private DateTime _lastStuckRelogAt = DateTime.MinValue;
        private double _walkLatencyMs;
        private const double LearnMaxLatencyMs = 1000;

        // Collision cells learned at runtime (map objects like planters are not in the .att file).
        // The cache is scoped per game server and map: two servers can share a map id but not the map.
        private readonly Dictionary<string, HashSet<(int X, int Y)>> _learnedBlocked = new();
        private readonly object _collisionLock = new();
        private string _gameServerHost = string.Empty;
        private int _gameServerPort;
        private CancellationTokenSource? _farmCts;
        private CancellationTokenSource? _cancellationTokenSource;
        private bool _autoReconnect = true;
        private int _reconnectRunning;
        private int _disconnectHandling;
        private string? _lastCharacterName;
        private volatile bool _disposing;
        private DateTime _lastPacketAt = DateTime.UtcNow;
        private readonly Dictionary<byte, byte> _serverDirectionMap;
        private readonly HashSet<string> _pickupFilter = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<string> _partyAutoAcceptFrom = new();
        private readonly Dictionary<string, string> _autoWhisper = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, DateTime> _lastAutoWhisperAt = new(StringComparer.OrdinalIgnoreCase);
        private readonly object _autoWhisperLock = new();
        private readonly Dictionary<ushort, DateTime> _pickupBlockedUntil = new();

        private static readonly Dictionary<string, string[]> PickupAliases = new(StringComparer.OrdinalIgnoreCase)
        {
            ["bless"] = new[] { "jewel of bless", "joya de bendición", "joya de bendicion", "joyas de bendición", "joyas de bendicion", "packed jewel of bless" },
            ["blessing"] = new[] { "jewel of bless", "joya de bendición", "joya de bendicion", "joyas de bendición", "joyas de bendicion", "packed jewel of bless" },
            ["soul"] = new[] { "jewel of soul", "joya de alma", "joyas de alma", "packed jewel of soul", "manojo de joyas de alma" },
            ["life"] = new[] { "jewel of life", "joya de vida", "joyas de vida", "packed jewel of life", "fardo de joyas de la vida", "joya de la vida" },
            ["chaos"] = new[] { "jewel of chaos", "joya de caos", "joyas de caos", "packed jewel of chaos", "fardo de joyas del caos" },
            ["creation"] = new[] { "jewel of creation", "joya de la creación", "joya de la creacion", "joyas de la creación", "joyas de la creacion", "packed jewel of creation", "fardo de joyas de la creación" },
            ["guardian"] = new[] { "jewel of guardian", "joya de guardián", "joya de guardian", "packed jewel of guardian", "fardo de joyas guardián" },
            ["harmony"] = new[] { "jewel of harmony", "joya de la armonía", "joya de armonia", "packed jewel of harmony", "fardo de joyas de la armonía" },
        };

        public MainWindowViewModel ViewModel => _viewModel;
        public bool IsInGame => _characterState.IsInGame;
        public ushort GetCharacterId() => _characterState.Id;
        public string GetCharacterName() => _characterState.Name;
        public bool IsConnected => _connectionManager.IsConnected;
        public bool LastPickupSucceeded { get; set; } = false;
        public bool PickupHandled { get; set; } = false;

        /// <summary>Skill used by the helper/attack actions (0 = basic hit).</summary>
        public ushort SelectedSkillId { get; set; }

        /// <summary>When true, incoming trade requests are accepted automatically (the confirm button still has to be pressed).</summary>
        public bool TradeAutoAccept { get; set; } = true;

        /// <summary>When true, incoming party invites are accepted automatically.</summary>
        public bool PartyAutoAccept { get; set; } = true;


        public SimpleLoginClient(ILoggerFactory loggerFactory, MuOnlineSettings settings, MainWindowViewModel viewModel, CharacterState characterState, ScopeManager scopeManager)
        {
            _loggerFactory = loggerFactory;
            _logger = loggerFactory.CreateLogger<SimpleLoginClient>();
            _settings = settings;
            _viewModel = viewModel;
            _characterState = characterState;
            _scopeManager = scopeManager;

            // Self-healing: if the server ever places us on a cell we marked blocked, it wasn't
            // blocked (a laggy timeout or a moved object). Remove it instead of trusting the cache.
            _characterState.PositionUpdated += OnCharacterPositionUpdated;

            var clientVersionBytes = Encoding.ASCII.GetBytes(settings.ClientVersion);
            var clientSerialBytes = Encoding.ASCII.GetBytes(settings.ClientSerial);
            // Odczytaj enum z przestrzeni nazw MuOnlineConsole.Client
            var targetVersion = System.Enum.Parse<TargetProtocolVersion>(settings.ProtocolVersion, ignoreCase: true);

            // Inicjalizacja serwisów i routera
            _connectionManager = new ConnectionManager(loggerFactory, EncryptKeys, DecryptKeys);
            _loginService = new LoginService(_connectionManager, _loggerFactory.CreateLogger<LoginService>(), clientVersionBytes, clientSerialBytes, Xor3Keys);
            _characterService = new CharacterService(_connectionManager, _loggerFactory.CreateLogger<CharacterService>());
            _connectServerService = new ConnectServerService(_connectionManager, _loggerFactory.CreateLogger<ConnectServerService>());

            // Przekaż 'this', aby handlery miały dostęp do ViewModelu i innych metod klienta
            _packetRouter = new PacketRouter(loggerFactory, _characterService, _loginService, targetVersion, this, _characterState, _scopeManager, _settings);

            _serverDirectionMap = settings.DirectionMap;

            if (settings.PickupFilter != null)
            {
                foreach (var term in settings.PickupFilter.Where(t => !string.IsNullOrWhiteSpace(t)))
                    _pickupFilter.Add(term.Trim());
            }
            if (settings.PartyAutoAcceptFrom != null)
            {
                foreach (var name in settings.PartyAutoAcceptFrom.Where(n => !string.IsNullOrWhiteSpace(n)))
                    _partyAutoAcceptFrom.Add(name.Trim());
            }
            if (settings.AutoWhisper != null)
            {
                foreach (var kv in settings.AutoWhisper)
                {
                    if (!string.IsNullOrWhiteSpace(kv.Key) && !string.IsNullOrWhiteSpace(kv.Value))
                        _autoWhisper[kv.Key.Trim()] = kv.Value;
                }
            }

            _viewModel.UpdateConnectionState(_currentState);
        }

        public async Task RunAsync()
        {
            _viewModel.AddLogMessage("🚀 Starting client execution (GUI Mode)...", LogLevel.Information);
            StartFileCommandWatcher();
            _cancellationTokenSource = new CancellationTokenSource();
            var cancellationToken = _cancellationTokenSource.Token;
            _ = Task.Run(WatchdogLoopAsync);

            try
            {
                await Task.Delay(Timeout.Infinite, cancellationToken); // Czekaj na anulowanie
            }
            catch (OperationCanceledException)
            {
                _viewModel.AddLogMessage("🛑 Main execution loop cancelled.", LogLevel.Information);
            }
            catch (Exception ex)
            {
                _viewModel.AddLogMessage($"💥 Unexpected error in main execution loop: {ex.Message}", LogLevel.Error);
                _logger.LogError(ex, "💥 Unexpected error in main execution loop.");
            }
            finally
            {
                _viewModel.AddLogMessage("Shutting down client...", LogLevel.Information);
                if (_cancellationTokenSource != null && !_cancellationTokenSource.IsCancellationRequested)
                {
                    _cancellationTokenSource.Cancel();
                }
            }
        }

        public async Task ConnectToConnectServerAsync()
        {
            if (_connectionManager.IsConnected)
            {
                _viewModel.AddLogMessage("🔌 Already connected. Disconnect first.", LogLevel.Warning);
                return;
            }

            var cancellationToken = _cancellationTokenSource?.Token ?? CancellationToken.None;
            if (cancellationToken.IsCancellationRequested)
            {
                _viewModel.AddLogMessage("🚫 Connection attempt cancelled before starting.", LogLevel.Warning);
                return;
            }

            _currentState = ClientConnectionState.ConnectingToConnectServer;
            _viewModel.UpdateConnectionState(_currentState);
            _viewModel.AddLogMessage($"🔌 Attempting connection to Connect Server {_settings.ConnectServerHost}:{_settings.ConnectServerPort}...", LogLevel.Information);
            _packetRouter.SetRoutingMode(true);

            if (await _connectionManager.ConnectAsync(_settings.ConnectServerHost, _settings.ConnectServerPort, false, cancellationToken))
            {
                var csConnection = _connectionManager.Connection;
                if (csConnection != null)
                {
                    // NAJPIERW ustaw stan i zaktualizuj UI
                    _currentState = ClientConnectionState.ConnectedToConnectServer;
                    _viewModel.UpdateConnectionState(_currentState);
                    _viewModel.AddLogMessage("✅ Successfully connected to Connect Server. Listener starting...", LogLevel.Information); // Zmień trochę log

                    // Następnie zasubskrybuj eventy
                    csConnection.PacketReceived += HandlePacketAsync;
                    csConnection.Disconnected += HandleDisconnectAsync;

                    // Na końcu uruchom nasłuchiwanie
                    _connectionManager.StartReceiving(cancellationToken);

                    // NIE wywołuj tutaj RequestServerList
                }
                else
                {
                    _viewModel.AddLogMessage("❌ Connection to CS succeeded but connection object is null.", LogLevel.Error);
                    _currentState = ClientConnectionState.Disconnected;
                    _viewModel.UpdateConnectionState(_currentState);
                }
            }
            else
            {
                _viewModel.AddLogMessage("❌ Connection to Connect Server failed.", LogLevel.Error);
                _currentState = ClientConnectionState.Disconnected;
                _viewModel.UpdateConnectionState(_currentState);
            }
        }

        public void StoreServerList(List<ServerInfo> servers)
        {
            _serverList = servers;
            _currentState = ClientConnectionState.ReceivedServerList;
            _viewModel.UpdateConnectionState(_currentState);
            _viewModel.DisplayServerList(servers);
            _viewModel.AddLogMessage($"📝 Server list received with {servers.Count} servers. Select a server in the UI.", LogLevel.Information);
        }

        public async Task HandleServerSelectionAsync(ushort serverId)
        {
            if (_currentState != ClientConnectionState.ReceivedServerList)
            {
                _viewModel.AddLogMessage($"⚠️ Cannot select server {serverId}, not in the correct state ({_currentState}).", LogLevel.Warning);
                return;
            }

            _viewModel.AddLogMessage($"👉 Requesting connection details for Server ID {serverId}...", LogLevel.Information);
            _currentState = ClientConnectionState.RequestingConnectionInfo;
            _viewModel.UpdateConnectionState(_currentState);
            await _connectServerService.RequestConnectionInfoAsync(serverId);
        }

        public async void SwitchToGameServer(string host, int port)
        {
            _gameServerHost = host;
            _gameServerPort = port;
            _logger.LogInformation("🧱 Learned collisions are stored per server ({Key}).", CurrentServerKey);
            if (_currentState != ClientConnectionState.RequestingConnectionInfo && _currentState != ClientConnectionState.ReceivedConnectionInfo)
            {
                _viewModel.AddLogMessage($"⚠️ Received game server info {host}:{port} in unexpected state ({_currentState}). Ignoring.", LogLevel.Warning);
                return;
            }
            _currentState = ClientConnectionState.ReceivedConnectionInfo;
            _viewModel.UpdateConnectionState(_currentState);

            _viewModel.AddLogMessage("🔌 Disconnecting from Connect Server...", LogLevel.Information);

            var oldConnection = _connectionManager.Connection;
            if (oldConnection != null)
            {
                try { oldConnection.PacketReceived -= HandlePacketAsync; } catch { /* Ignore */ }
                try { oldConnection.Disconnected -= HandleDisconnectAsync; } catch { /* Ignore */ }
            }

            await _connectionManager.DisconnectAsync();

            _viewModel.AddLogMessage($"🔌 Connecting to Game Server {host}:{port}...", LogLevel.Information);
            _currentState = ClientConnectionState.ConnectingToGameServer;
            _viewModel.UpdateConnectionState(_currentState);
            _packetRouter.SetRoutingMode(false);

            if (await _connectionManager.ConnectAsync(host, port, true, _cancellationTokenSource?.Token ?? default))
            {
                var newConnection = _connectionManager.Connection;
                if (newConnection != null)
                {
                    newConnection.PacketReceived += HandlePacketAsync;
                    newConnection.Disconnected += HandleDisconnectAsync;
                    _connectionManager.StartReceiving(_cancellationTokenSource?.Token ?? default);
                    // ---> POPRAWKA STANU TUTAJ <---
                    _currentState = ClientConnectionState.ConnectedToGameServer; // Ustaw stan Connected, czekaj na F1 00
                    _viewModel.UpdateConnectionState(_currentState);
                    _viewModel.AddLogMessage("✅ Connected to Game Server. Waiting for welcome packet...", LogLevel.Information);
                    _viewModel.InvalidateTerrainOverlay(_characterState.MapId);
                    // NIE wywołuj SendLoginRequest tutaj
                }
                else
                {
                    _viewModel.AddLogMessage("❌ Connection to GS succeeded but connection object is null.", LogLevel.Error);
                    _currentState = ClientConnectionState.Disconnected;
                    _viewModel.UpdateConnectionState(_currentState);
                    _cancellationTokenSource?.Cancel();
                }
            }
            else
            {
                _viewModel.AddLogMessage($"❌ Connection to Game Server {host}:{port} failed.", LogLevel.Error);
                _currentState = ClientConnectionState.Disconnected;
                _viewModel.UpdateConnectionState(_currentState);
                _cancellationTokenSource?.Cancel();
            }
        }

        public void SendLoginRequest()
        {
            if (_currentState != ClientConnectionState.ConnectedToGameServer)
            {
                _viewModel.AddLogMessage($"⚠️ Cannot send login request, not connected to Game Server or in wrong state ({_currentState}).", LogLevel.Warning);
                return;
            }
            _currentState = ClientConnectionState.Authenticating;
            _viewModel.UpdateConnectionState(_currentState);
            _viewModel.AddLogMessage("🔑 Sending Login Request...", LogLevel.Information);
            Task.Run(() => _loginService.SendLoginRequestAsync(_settings.Username, _settings.Password));
        }

        public Task SelectCharacterInteractivelyAsync(List<(string Name, CharacterClassNumber Class)> characters)
        {
            if (characters.Count == 0)
            {
                _viewModel.AddLogMessage("⚠️ No characters available on the account.", LogLevel.Warning);
                return Task.CompletedTask;
            }
            _pendingCharacterSelection = characters;
            _viewModel.DisplayCharacterList(characters);
            _viewModel.AddLogMessage("🧍 Character list received. Select a character in the UI.", LogLevel.Information);
            _currentState = ClientConnectionState.ConnectedToGameServer;
            _viewModel.UpdateConnectionState(_currentState);
            _viewModel.AutoSelectCharacter(_lastCharacterName);
            return Task.CompletedTask;
        }

        public async Task HandleSelectCharacterCommandAsync(string characterName) // Zmieniono typ argumentu
        {
            if (_currentState != ClientConnectionState.ConnectedToGameServer)
            {
                _viewModel.AddLogMessage($"Cannot select character, invalid state: {_currentState}", LogLevel.Warning);
                return;
            }

            // Znajdź klasę postaci na podstawie nazwy
            CharacterClassNumber selectedClass = CharacterClassNumber.DarkWizard;
            if (_pendingCharacterSelection != null)
            {
                var found = _pendingCharacterSelection.FirstOrDefault(c => c.Name.Equals(characterName, StringComparison.OrdinalIgnoreCase));
                if (found != default) selectedClass = found.Class;
                else
                {
                    _viewModel.AddLogMessage($"Character '{characterName}' not found in the list.", LogLevel.Warning);
                    return; // Nie kontynuuj, jeśli postać nie istnieje na liście
                }
            }
            else
            {
                _viewModel.AddLogMessage("Character list not available for validation.", LogLevel.Warning);
                // Można kontynuować bez walidacji klasy lub przerwać
                // return;
            }

            _logger.LogInformation("🎯 Handling character selection command: {Name} ({Class})", characterName, CharacterClassDatabase.GetClassName(selectedClass));

            _characterState.Name = characterName;
            _characterState.Class = selectedClass;
            _lastCharacterName = characterName;

            _currentState = ClientConnectionState.SelectingCharacter;
            _viewModel.UpdateConnectionState(_currentState);
            _viewModel.AddLogMessage($"⏳ Selecting character: {characterName}...", LogLevel.Information);

            await _characterService.SelectCharacterAsync(characterName);
            _pendingCharacterSelection = null; // Wyczyść listę po próbie wyboru
        }

        public Task RequestServerList()
        {
            // Zmieniony warunek:
            if (_currentState != ClientConnectionState.ConnectedToConnectServer)
            {
                _viewModel.AddLogMessage($"⚠️ Cannot request server list, state is {_currentState} (Expected: ConnectedToConnectServer).", LogLevel.Warning);
                return Task.CompletedTask;
            }

            _viewModel.AddLogMessage("Requesting server list...", LogLevel.Information);
            _currentState = ClientConnectionState.RequestingServerList; // Ustaw stan PRZED wysłaniem żądania
            _viewModel.UpdateConnectionState(_currentState);
            return _connectServerService.RequestServerListAsync(); // Wyślij żądanie
        }

        /// <summary>
        /// Processes commands received from the UI (ViewModel). Made public for ViewModel access.
        /// </summary>
        public async Task ProcessCommandAsync(string commandLine)
        {
            _viewModel.AddLogMessage($"Processing UI command: {commandLine}", LogLevel.Debug);
            var parts = commandLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0) return;

            var command = parts[0].ToLowerInvariant();
            var args = parts.Skip(1).ToArray();

            // General commands handled by ViewModel/UI directly
            if (command == "exit" || command == "help" || command == "clearlog")
            {
                _viewModel.AddLogMessage($"Command '{command}' handled by UI.", LogLevel.Debug);
                return;
            }

            // Scriptable entry point: connect to the Connect Server without clicking the UI.
            if (command == "cs")
            {
                await ConnectToConnectServerAsync();
                return;
            }

            // Route command based on current state
            if (_currentState >= ClientConnectionState.ConnectedToGameServer && _currentState != ClientConnectionState.Disconnected) // Stany od ConnectedToGameServer wzwyż
            {
                // Sprawdź, czy to nie jest komenda CS wpisana w stanie GS
                if (command == "connect" || command == "refresh")
                {
                    _viewModel.AddLogMessage($"Command '{command}' is not valid in state {_currentState}.", LogLevel.Warning);
                    return;
                }
                await HandleGameServerCommandInternalAsync(command, args);
            }
            else if (_currentState == ClientConnectionState.ReceivedServerList || _currentState == ClientConnectionState.ConnectedToConnectServer)
            {
                await HandleConnectServerCommandInternalAsync(command, args);
            }
            else
            {
                _viewModel.AddLogMessage($"Cannot process command '{command}' in state {_currentState}.", LogLevel.Warning);
            }
        }

        // Internal handlers remain private
        private async Task HandleGameServerCommandInternalAsync(string command, string[] args)
        {
            switch (command)
            {
                case "move": await HandleMoveCommandAsync(args); break;
                case "walkto": await HandleWalkToCommandAsync(args); break;
                case "walk": await HandleWalkCommandAsync(args); break;
                case "pickup": await HandlePickupCommandAsync(args); break;
                case "pickupfilter": HandlePickupFilterCommand(args); break;
                case "warp": await HandleWarpCommandAsync(args); break;
                case "teleport":
                case "tp": await HandleTeleportCommandAsync(args); break;
                case "nova": await HandleNovaCommandAsync(args); break;
                case "guildleave": await HandleGuildLeaveCommandAsync(args); break;
                case "guildkick": await HandleGuildKickCommandAsync(args); break;
                case "selfskill": await HandleSkillCommandAsync(args.Length == 1 ? new[] { args[0], "self" } : args); break;
                case "report": WriteStateReport(); break;
                case "monsters": ListNearbyMonsters(); break;
                case "state": LogCurrentState(); break;
                case "farm": StartFarm(); break;
                case "stopfarm": StopFarm(); break;
                case "follow":
                    if (args.Length == 1) StartFollow(args[0]);
                    else _viewModel.AddLogMessage("Usage: follow <playerName|playerId>", LogLevel.Warning);
                    break;
                case "stopfollow": StopFollow(); break;
                case "players": ListNearbyPlayers(); break;
                case "attack": await HandleAttackCommandAsync(args); break;
                case "say": await HandleSayCommandAsync(args); break;
                case "whisper": await HandleWhisperCommandAsync(args); break;
                case "talk": await HandleTalkCommandAsync(args); break;
                case "npc": ListNearbyNpcs(); break;
                case "engage": await HandleEngageCommandAsync(args); break;
                case "engagenear": await HandleEngageNearCommandAsync(); break;
                case "shop": await HandleShopCommandAsync(); break;
                case "selljunk": await HandleSellJunkCommandAsync(args); break;
                case "vault": await HandleVaultCommandAsync(args); break;
                case "deposit": await HandleDepositCommandAsync(args); break;
                case "withdraw": await HandleWithdrawCommandAsync(args); break;
                case "chaos": await HandleChaosCommandAsync(args); break;
                case "jewelmix": await HandleJewelMixCommandAsync(args); break;
                case "setskill":
                    if (args.Length == 1 && ushort.TryParse(args[0], out ushort skillSet))
                    {
                        SelectedSkillId = skillSet;
                        _viewModel.SelectedSkillId = skillSet;
                        _viewModel.SelectedSkillOption = _viewModel.SkillOptions.FirstOrDefault(o => o.Id == skillSet);
                        _viewModel.AddLogMessage(skillSet == 0
                            ? "⚔️ Ataque básico seleccionado."
                            : $"✨ Skill {skillSet} ({SkillDatabase.GetName(skillSet)}) seleccionada.", LogLevel.Information);
                    }
                    else _viewModel.AddLogMessage("Usage: setskill <skillId|0>", LogLevel.Warning);
                    break;
                case "inv": HandleInventoryCommand(); break;
                case "refreshinv": await _characterService.SendInventoryRequestAsync(); break;
                case "equip": await HandleEquipCommandAsync(args); break;
                case "unequip": await HandleUnequipCommandAsync(args); break;
                case "use": await HandleUseCommandAsync(args); break;
                case "buy": await HandleBuyCommandAsync(args); break;
                case "sell": await HandleSellCommandAsync(args); break;
                case "store": HandleStoreCommand(); break;
                case "buff": await HandleBuffCommandAsync(); break;
                case "config": HandleConfigCommand(); break;
                case "set": HandleSetCommand(args); break;
                case "drop": await HandleDropCommandAsync(args); break;
                case "block": HandleBlockCommand(args); break;
                case "unblock": HandleUnblockCommand(args); break;
                case "moveitem": await HandleMoveItemCommandAsync(args); break;
                case "respawn": await _characterService.SendRespawnRequestAsync(); break;
                case "closenpc": await _characterService.SendCloseNpcDialogAsync(); break;
                case "mapcenter": _viewModel.CenterMapOnPlayer(); break;
                case "mapzoom":
                    if (args.Length == 1 && double.TryParse(args[0], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double zoomFactor))
                    {
                        _viewModel.ZoomMapBy(zoomFactor);
                    }
                    else _viewModel.AddLogMessage("Usage: mapzoom <factor>", LogLevel.Warning);
                    break;
                case "mappan":
                    if (args.Length == 2 &&
                        double.TryParse(args[0], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double panX) &&
                        double.TryParse(args[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double panY))
                    {
                        _viewModel.PanMap(panX, panY);
                    }
                    else _viewModel.AddLogMessage("Usage: mappan <dx> <dy>", LogLevel.Warning);
                    break;
                case "stop":
                case "cancel":
                    CancelAllActions();
                    break;
                case "equipment": HandleEquipmentCommand(); break;
                case "item": HandleItemInfoCommand(args); break;
                case "party": HandlePartyCommand(); break;
                case "partyaccept": await HandlePartyAcceptCommandAsync(args); break;
                case "partyinvite":
                    if (args.Length == 1 && ushort.TryParse(args[0], out ushort inviteId))
                    {
                        await _characterService.SendPartyInviteAsync(inviteId);
                        _viewModel.AddLogMessage($"👥 Party invite sent to {inviteId:X4}.", LogLevel.Information);
                    }
                    else _viewModel.AddLogMessage("Usage: partyinvite <playerId>", LogLevel.Warning);
                    break;
                case "partylist": await _characterService.SendPartyListRequestAsync(); break;
                case "queststate": await _characterService.SendLegacyQuestStateRequestAsync(); break;
                case "questset": await HandleQuestSetCommandAsync(args); break;
                case "npcaction": await HandleNpcActionCommandAsync(args); break;
                case "gate": await HandleGateCommandAsync(args); break;
                case "partyauto":
                    if (args.Length == 1 && (args[0] == "on" || args[0] == "off"))
                    {
                        PartyAutoAccept = args[0] == "on";
                        _viewModel.AddLogMessage($"👥 Party auto-accept: {PartyAutoAccept}.", LogLevel.Information);
                    }
                    else _viewModel.AddLogMessage("Usage: partyauto on|off", LogLevel.Warning);
                    break;
                case "trade": await HandleTradeCommandAsync(args); break;
                case "tradeaccept": await _characterService.SendTradeResponseAsync(true); break;
                case "tradedecline": await _characterService.SendTradeResponseAsync(false); break;
                case "trademoney":
                    if (args.Length == 1 && uint.TryParse(args[0], out uint moneyAmount))
                        await _characterService.SendSetTradeMoneyAsync(moneyAmount);
                    else _viewModel.AddLogMessage("Usage: trademoney <amount>", LogLevel.Warning);
                    break;
                case "tradeadd": await HandleTradeAddCommandAsync(args); break;
                case "traderemove": await HandleTradeRemoveCommandAsync(args); break;
                case "tradeok": await _characterService.SendTradeButtonStateAsync(1); break;
                case "tradecancel": await _characterService.SendTradeCancelAsync(); break;
                case "tradeinfo": HandleTradeInfoCommand(); break;
                case "tradeauto":
                    if (args.Length == 1 && (args[0] == "on" || args[0] == "off"))
                    {
                        TradeAutoAccept = args[0] == "on";
                        _viewModel.AddLogMessage($"🤝 Trade auto-accept: {TradeAutoAccept}.", LogLevel.Information);
                    }
                    else _viewModel.AddLogMessage("Usage: tradeauto on|off", LogLevel.Warning);
                    break;
                case "skill": await HandleSkillCommandAsync(args); break;
                case "skillnear": await HandleSkillNearCommandAsync(args); break;
                case "select": // DODAJ TEN CASE
                    if (_currentState == ClientConnectionState.ConnectedToGameServer) // Sprawdź, czy jesteśmy w stanie wyboru postaci
                    {
                        // Wywołaj metodę obsługi z argumentami (nazwą postaci)
                        // W tym przypadku argumenty pochodzą z tekstu, więc łączymy je z powrotem
                        if (args.Length >= 1)
                        {
                            string characterNameFromCommand = string.Join(" ", args); // Połącz, jeśli nazwa ma spacje
                            await HandleSelectCharacterCommandAsync(characterNameFromCommand);
                        }
                        else
                        {
                            _viewModel.AddLogMessage("Usage: select <Character Name>", LogLevel.Warning);
                        }
                    }
                    else
                    {
                        _viewModel.AddLogMessage("Cannot select character in the current state.", LogLevel.Warning);
                    }
                    break;
                default: _viewModel.AddLogMessage($"❓ Unknown game command: {command}", LogLevel.Warning); break;
            }
        }

        private async Task HandleConnectServerCommandInternalAsync(string command, string[] args)
        {
            switch (command)
            {
                case "connect":
                    if (args.Length == 1 && ushort.TryParse(args[0], out ushort serverId)) await HandleServerSelectionAsync(serverId);
                    else _viewModel.AddLogMessage("Usage: connect <ServerID>", LogLevel.Warning);
                    break;
                case "refresh": await RequestServerList(); break;
                default: _viewModel.AddLogMessage($"❓ Unknown CS command or invalid state: {command}", LogLevel.Warning); break;
            }
        }

        /// <summary>
        /// Cancels everything the client is doing: walking, farm, follow and the open NPC dialog.
        /// </summary>
        public void CancelAllActions()
        {
            _cancelMovement = true;
            _logger.LogInformation("⏹️ CancelAllActions requested.");
            StopFarm();
            StopFollow();
            _ = _characterService.SendCloseNpcDialogAsync();
            _viewModel.AddLogMessage("⏹️ Acciones canceladas (caminata/helper/follow).", LogLevel.Information);
        }

        private async Task HandleMoveCommandAsync(string[] args)
        {
            if (!IsInGame) { _viewModel.AddLogMessage("Cannot move - not in game.", LogLevel.Warning); return; }
            if (_isWalking) { _viewModel.AddLogMessage("🚶 Cannot move - already walking.", LogLevel.Warning); return; }
            if (args.Length == 2 && byte.TryParse(args[0], out byte x) && byte.TryParse(args[1], out byte y))
            {
                await _characterService.SendInstantMoveRequestAsync(x, y);
            }
            else { _viewModel.AddLogMessage("Usage: move <X> <Y>", LogLevel.Warning); }
        }

        private async Task HandleWalkToCommandAsync(string[] args)
        {
            if (!IsInGame) { _viewModel.AddLogMessage("Cannot walk - not in game.", LogLevel.Warning); return; }

            if (_isWalking)
            {
                // A new destination redirects the current walk (like clicking again in the game client).
                _cancelMovement = true;
                for (int i = 0; i < 40 && _isWalking; i++)
                {
                    await Task.Delay(50);
                }
            }

            _cancelMovement = false;
            if (args.Length == 2 && byte.TryParse(args[0], out byte targetX) && byte.TryParse(args[1], out byte targetY))
            {
                _viewModel.AddLogMessage($"🚶 Walking to ({targetX},{targetY})...", LogLevel.Information);
                await WalkPathAsync(targetX, targetY);
            }
            else { _viewModel.AddLogMessage("Usage: walkto <X> <Y>", LogLevel.Warning); }
        }

        private TerrainMap? _terrain;
        private int _terrainMapId = -1;

        /// <summary>
        /// Key that identifies the game server. Learned object collisions belong to a server, so the
        /// same map id on another server starts from a clean slate.
        /// </summary>
        private string CurrentServerKey
        {
            get
            {
                string raw = string.IsNullOrWhiteSpace(_gameServerHost)
                    ? $"{_settings.ConnectServerHost}_{_settings.ConnectServerPort}"
                    : $"{_gameServerHost}_{_gameServerPort}";

                var sb = new System.Text.StringBuilder(raw.Length);
                foreach (char c in raw)
                {
                    sb.Append(char.IsLetterOrDigit(c) ? char.ToLowerInvariant(c) : '_');
                }

                return sb.ToString();
            }
        }

        private static string CollisionDirectory()
        {
            string dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "MuOnlineConsole");
            Directory.CreateDirectory(dir);
            return dir;
        }

        private string LearnedCollisionPath(int mapId)
            => Path.Combine(CollisionDirectory(), $"collisions_{CurrentServerKey}_{mapId}.txt");

        /// <summary>Copies the old per-map file (before per-server scoping) into this server's file.</summary>
        private void TryMigrateLegacyCollisions(int mapId, HashSet<(int X, int Y)> set)
        {
            try
            {
                string legacy = Path.Combine(CollisionDirectory(), $"collisions_{mapId}.txt");
                if (!File.Exists(legacy)) return;

                foreach (var line in File.ReadAllLines(legacy))
                {
                    var parts = line.Split(',');
                    if (parts.Length == 2 && int.TryParse(parts[0], out int x) && int.TryParse(parts[1], out int y))
                    {
                        set.Add((x, y));
                    }
                }

                if (set.Count > 0)
                {
                    File.WriteAllLines(LearnedCollisionPath(mapId), set.Select(c => $"{c.X},{c.Y}"));
                    _logger.LogInformation("🧱 Migrated {Count} legacy collision cells to server {Server} map {Map}.",
                        set.Count, CurrentServerKey, mapId);
                }
            }
            catch
            {
                // migration is best effort
            }
        }

        private HashSet<(int X, int Y)> GetOrLoadLearnedCollisions(int mapId)
        {
            lock (_collisionLock)
            {
                string key = $"{CurrentServerKey}|{mapId}";
                if (_learnedBlocked.TryGetValue(key, out var cached)) return cached;

                var set = new HashSet<(int X, int Y)>();
                bool loadedPerServer = false;
                try
                {
                    string path = LearnedCollisionPath(mapId);
                    if (File.Exists(path))
                    {
                        loadedPerServer = true;
                        foreach (var line in File.ReadAllLines(path))
                        {
                            var parts = line.Split(',');
                            if (parts.Length == 2 && int.TryParse(parts[0], out int x) && int.TryParse(parts[1], out int y))
                            {
                                set.Add((x, y));
                            }
                        }
                    }
                }
                catch
                {
                    // ignore a broken cache
                }

                if (!loadedPerServer)
                {
                    TryMigrateLegacyCollisions(mapId, set);
                }

                _learnedBlocked[key] = set;
                return set;
            }
        }

        /// <summary>Collision cells learned for a map on the current server.</summary>
        public IReadOnlyCollection<(int X, int Y)> GetLearnedCollisions(int mapId)
        {
            lock (_collisionLock)
            {
                return GetOrLoadLearnedCollisions(mapId).ToList();
            }
        }

        private void LearnCollision(int mapId, int x, int y)
        {
            bool added;
            lock (_collisionLock)
            {
                var set = GetOrLoadLearnedCollisions(mapId);
                added = set.Add((x, y));
                if (added)
                {
                    try
                    {
                        File.AppendAllText(LearnedCollisionPath(mapId), $"{x},{y}{Environment.NewLine}");
                    }
                    catch
                    {
                        // ignore write errors
                    }
                }
            }

            if (!added) return;

            _logger.LogInformation("🧱 Learned collision at ({X},{Y}) on map {Map} ({Server})", x, y, mapId, CurrentServerKey);
            _viewModel.AddLogMessage($"🧱 Colisión aprendida en ({x},{y}).", LogLevel.Debug);
            _viewModel.InvalidateTerrainOverlay(mapId);
        }

        private void ForgetCollision(int mapId, int x, int y)
        {
            bool removed;
            lock (_collisionLock)
            {
                var set = GetOrLoadLearnedCollisions(mapId);
                removed = set.Remove((x, y));
                if (removed)
                {
                    try
                    {
                        File.WriteAllLines(LearnedCollisionPath(mapId), set.Select(c => $"{c.X},{c.Y}"));
                    }
                    catch
                    {
                        // ignore write errors
                    }
                }
            }

            if (!removed) return;

            _logger.LogInformation("🧱 Unblocked cell ({X},{Y}) on map {Map} ({Server})", x, y, mapId, CurrentServerKey);
            _viewModel.AddLogMessage($"🧱 Celda ({x},{y}) desbloqueada.", LogLevel.Debug);
            _viewModel.InvalidateTerrainOverlay(mapId);
        }

        private void HandleBlockCommand(string[] args)
        {
            if (args.Length != 2 || !byte.TryParse(args[0], out byte bx) || !byte.TryParse(args[1], out byte by))
            {
                _viewModel.AddLogMessage("Usage: block <X> <Y>", LogLevel.Warning);
                return;
            }

            LearnCollision(_characterState.MapId, bx, by);
        }

        private void HandleUnblockCommand(string[] args)
        {
            if (args.Length != 2 || !byte.TryParse(args[0], out byte bx) || !byte.TryParse(args[1], out byte by))
            {
                _viewModel.AddLogMessage("Usage: unblock <X> <Y>", LogLevel.Warning);
                return;
            }

            ForgetCollision(_characterState.MapId, bx, by);
        }

        private TerrainMap? GetTerrain()
        {
            if (_terrainMapId == _characterState.MapId && _terrain != null)
            {
                return _terrain;
            }

            string mapsDirectory = Path.Combine(AppContext.BaseDirectory, "maps");
            string terrainFile = Path.Combine(mapsDirectory, $"{_characterState.MapId}.att");
            _terrain = TerrainMap.TryLoad(terrainFile);
            _terrainMapId = _characterState.MapId;

            if (_terrain == null)
            {
                _logger.LogWarning("No terrain map found at {Path}; A* navigation disabled for this map.", terrainFile);
            }

            return _terrain;
        }

        private readonly SemaphoreSlim _walkGate = new(1, 1);

        /// <summary>
        /// Waits until the server confirmed the walk block, so a new walk packet is never sent while
        /// the previous one is still being processed (that made the character rubber-band and made
        /// NPC interactions fail because the server position was out of sync).
        /// </summary>
        /// <summary>
        /// Timeout for one step, adapted to the measured round-trip. A fixed timeout makes lag look
        /// like a wall and pollutes the learned collisions, so a slow link gets a longer window.
        /// </summary>
        private int StepTimeoutMs => Math.Clamp((int)(_walkLatencyMs * 3 + 700), 1800, 6000);

        private void UpdateWalkLatency(double latencyMs)
        {
            if (latencyMs <= 0) return;
            _walkLatencyMs = _walkLatencyMs <= 1 ? latencyMs : (_walkLatencyMs * 0.75) + (latencyMs * 0.25);
        }

        private async Task<bool> WaitForWalkResultAsync(int startX, int startY, int expectedX, int expectedY, int chunk)
        {
            var stopwatch = System.Diagnostics.Stopwatch.StartNew();
            int budget = chunk <= 1 ? StepTimeoutMs : 4000 + (chunk * 1000);
            var deadline = DateTime.UtcNow.AddMilliseconds(budget);
            var lastChange = DateTime.UtcNow;
            int lastX = _characterState.PositionX;
            int lastY = _characterState.PositionY;

            while (DateTime.UtcNow < deadline)
            {
                await Task.Delay(60);

                int x = _characterState.PositionX;
                int y = _characterState.PositionY;
                if (x == expectedX && y == expectedY)
                {
                    UpdateWalkLatency(stopwatch.Elapsed.TotalMilliseconds);
                    return true;
                }

                if (x != lastX || y != lastY)
                {
                    lastX = x;
                    lastY = y;
                    lastChange = DateTime.UtcNow;
                }
                else if ((x != startX || y != startY) && (DateTime.UtcNow - lastChange).TotalMilliseconds >= 900)
                {
                    // The server stopped somewhere before the expected tile (blocked step).
                    UpdateWalkLatency(stopwatch.Elapsed.TotalMilliseconds);
                    return true;
                }
            }

            bool moved = _characterState.PositionX != startX || _characterState.PositionY != startY;
            if (moved) UpdateWalkLatency(stopwatch.Elapsed.TotalMilliseconds);
            return moved;
        }

        /// <summary>Removes a learned cell if the server later reports us standing on it.</summary>
        private void OnCharacterPositionUpdated(byte x, byte y)
        {
            int mapId = _characterState.MapId;
            bool learnedHere;
            lock (_collisionLock)
            {
                learnedHere = GetOrLoadLearnedCollisions(mapId).Contains((x, y));
            }

            if (learnedHere)
            {
                ForgetCollision(mapId, x, y);
                _logger.LogInformation("🧱 Unlearned ({X},{Y}): the server placed us there.", x, y);
            }
        }

        /// <summary>
        /// Breadth-first search over the walkable terrain, returning the reachable cell closest to
        /// the goal. Used when the goal itself is unreachable (e.g. inside a building whose door the
        /// server blocks): the character walks to the closest point instead of looping forever.
        /// </summary>
        private (int X, int Y) FindClosestReachable(
            TerrainMap terrain, int startX, int startY, int goalX, int goalY,
            HashSet<(int X, int Y)> blockedCells, HashSet<(int X, int Y, byte Direction)> blockedMoves)
        {
            var visited = new HashSet<(int X, int Y)> { (startX, startY) };
            var queue = new Queue<(int X, int Y)>();
            queue.Enqueue((startX, startY));

            (int X, int Y) best = (startX, startY);
            double bestDistance = Math.Pow(startX - goalX, 2) + Math.Pow(startY - goalY, 2);
            int guard = 0;

            while (queue.Count > 0 && guard++ < 20000)
            {
                var current = queue.Dequeue();
                double distance = Math.Pow(current.X - goalX, 2) + Math.Pow(current.Y - goalY, 2);
                if (distance < bestDistance)
                {
                    bestDistance = distance;
                    best = current;
                }

                for (byte direction = 0; direction < 8; direction++)
                {
                    var (dx, dy) = DirectionOffsets[direction];
                    int nx = current.X + dx;
                    int ny = current.Y + dy;
                    if (nx is < 0 or > 255 || ny is < 0 or > 255) continue;
                    if (!terrain.IsWalkable(nx, ny)) continue;
                    if (blockedCells.Contains((nx, ny))) continue;
                    if (blockedMoves.Contains((current.X, current.Y, direction))) continue;
                    if (dx != 0 && dy != 0 &&
                        (!terrain.IsWalkable(current.X + dx, current.Y) || !terrain.IsWalkable(current.X, current.Y + dy) ||
                         blockedCells.Contains((current.X + dx, current.Y)) || blockedCells.Contains((current.X, current.Y + dy)))) continue;
                    if (!visited.Add((nx, ny))) continue;
                    queue.Enqueue((nx, ny));
                }
            }

            return best;
        }

        private async Task WalkPathAsync(byte targetX, byte targetY)
        {
            // Note: the cancel flag is NOT reset here. A queued walk must not undo a cancel; it is
            // cleared when the user starts a new action (walkto/engage/map click/farm/follow).

            // Only one walk sequence at a time; the server rejects overlapping walk requests.
            if (!await _walkGate.WaitAsync(4000))
            {
                _viewModel.AddLogMessage("🚶 Walk ignored: another movement is in progress.", LogLevel.Debug);
                return;
            }

            var terrain = GetTerrain();
            if (terrain == null)
            {
                try
                {
                    _isWalking = true;
                    await WalkSimpleTowardsAsync(targetX, targetY);
                }
                finally
                {
                    _isWalking = false;
                    _walkGate.Release();
                }
                return;
            }

            _isWalking = true;
            var blockedMoves = new HashSet<(int X, int Y, byte Direction)>();
            var blockedCells = new HashSet<(int X, int Y)>();
            var failures = new Dictionary<(int X, int Y), int>();

            // Living objects occupy their tile: the server rejects steps into them, so treat every
            // NPC/monster in scope as a wall while pathfinding.
            foreach (var occupied in _scopeManager.GetScopeItems(ScopeObjectType.Npc).OfType<NpcScopeObject>())
            {
                if (occupied.PositionX != 0 || occupied.PositionY != 0)
                {
                    blockedCells.Add((occupied.PositionX, occupied.PositionY));
                }
            }

            foreach (var learned in GetLearnedCollisions(_characterState.MapId))
            {
                blockedCells.Add(learned);
            }
            bool triedStandCell = false;
            int consecutiveFailures = 0;
            var started = DateTime.UtcNow;
            const int maxChunk = 1;
            const int stepPacingMs = 380; // single-step pacing survives the server walk speed check

            try
            {
                for (int iteration = 0; iteration < 500; iteration++)
                {
                    if (_cancelMovement)
                    {
                        _cancelMovement = false;
                        _logger.LogInformation("⏹️ Walk cancelled by user.");
                        _viewModel.AddLogMessage("⏹️ Caminata cancelada.", LogLevel.Information);
                        break;
                    }

                    if ((DateTime.UtcNow - started).TotalSeconds > 300)
                    {
                        _logger.LogWarning("🧭 Walk timeout at ({X},{Y}) towards ({TargetX},{TargetY}).", _characterState.PositionX, _characterState.PositionY, targetX, targetY);
                        _viewModel.AddLogMessage("🧭 Walk timeout; stopping.", LogLevel.Warning);
                        break;
                    }

                    int startX = _characterState.PositionX;
                    int startY = _characterState.PositionY;

                    if (startX == targetX && startY == targetY)
                    {
                        _viewModel.AddLogMessage($"🧭 Arrived at ({targetX},{targetY}).", LogLevel.Information);
                        break;
                    }

                    var path = PathFinder.FindPath(terrain, startX, startY, targetX, targetY, blockedMoves, blockedCells);
                    if (path == null && !triedStandCell)
                    {
                        // The clicked tile may be a wall/NPC: walk to the closest walkable neighbour instead.
                        triedStandCell = true;
                        var (standX, standY) = FindStandCell(targetX, targetY);
                        if (standX != targetX || standY != targetY)
                        {
                            targetX = standX;
                            targetY = standY;
                            continue;
                        }
                    }

                    if (path == null)
                    {
                        // The goal may be inside a building whose door the server blocks. Walk to the
                        // closest tile we can actually reach instead of retrying forever.
                        var closest = FindClosestReachable(terrain, startX, startY, targetX, targetY, blockedCells, blockedMoves);
                        if (closest.X != startX || closest.Y != startY)
                        {
                            _viewModel.AddLogMessage($"🧭 Destino inalcanzable; voy al punto más cercano ({closest.X},{closest.Y}).", LogLevel.Debug);
                            targetX = (byte)closest.X;
                            targetY = (byte)closest.Y;
                            triedStandCell = true;
                            continue;
                        }

                        _viewModel.AddLogMessage($"🧭 No path to ({targetX},{targetY}); stopping.", LogLevel.Warning);
                        break;
                    }

                    if (path.Count == 0)
                    {
                        break;
                    }

                    int chunk = Math.Min(maxChunk, path.Count);
                    int expectedX = startX;
                    int expectedY = startY;
                    for (int i = 0; i < chunk; i++)
                    {
                        var (dx, dy) = DirectionOffsets[path[i]];
                        expectedX += dx;
                        expectedY += dy;
                    }

                    var directions = path.Take(chunk).Select(TranslateDirection).ToArray();
                    var sentAt = DateTime.UtcNow;
                    await _characterService.SendWalkRequestAsync((byte)startX, (byte)startY, directions);

                    bool moved = await WaitForWalkResultAsync(startX, startY, expectedX, expectedY, chunk);

                    if (!moved && _walkLatencyMs > 450)
                    {
                        // Slow link: a movement packet may still be in flight. Give it one more full
                        // timeout window (without re-sending) before treating the step as blocked.
                        moved = await WaitForWalkResultAsync(startX, startY, expectedX, expectedY, chunk);
                    }

                    if (!moved)
                    {
                        // One silent rejection can be the server's speed check dropping the packet.
                        // Confirm with a single quick retry before declaring the cell blocked.
                        if (_characterState.PositionX != startX || _characterState.PositionY != startY)
                        {
                            moved = true;
                        }
                        else if (!_cancelMovement)
                        {
                            await Task.Delay(120);
                            await _characterService.SendWalkRequestAsync((byte)startX, (byte)startY, directions);
                            moved = await WaitForWalkResultAsync(startX, startY, expectedX, expectedY, chunk);
                        }
                    }

                    if (!moved)
                    {
                        var (dx, dy) = DirectionOffsets[path[0]];
                        var destination = (X: startX + dx, Y: startY + dy);
                        failures[destination] = failures.GetValueOrDefault(destination) + 1;
                        blockedMoves.Add((startX, startY, path[0]));

                        // Confirmed twice: remember the cell. With a slow link we keep it only for this
                        // walk (a delayed packet can look exactly like a wall) and never persist it.
                        if (blockedCells.Add(destination))
                        {
                            if (_walkLatencyMs <= LearnMaxLatencyMs)
                            {
                                LearnCollision(_characterState.MapId, destination.X, destination.Y);
                            }
                            else
                            {
                                _logger.LogInformation("⏳ Lag {Latency:F0} ms; collision ({X},{Y}) kept in memory only for this walk.",
                                    _walkLatencyMs, destination.X, destination.Y);
                            }
                        }

                        _logger.LogWarning("🧭 Step blocked at ({X},{Y}) dir {Dir}; re-routing (cell failures: {Count}).",
                            startX, startY, path[0], failures[destination]);

                        // Give the server a moment; retrying immediately keeps the walk queue desynchronized.
                        await Task.Delay(250);
                        consecutiveFailures++;

                        if (consecutiveFailures >= 2)
                        {
                            // The character may be inside a pocket (a building, or standing on/next to an
                            // object whose tile the server blocks). Give the server a moment first: after a
                            // burst of rejected steps it ignores walk packets for a while (speed check).
                            await Task.Delay(1800);

                            bool escaped = false;
                            for (byte escapeDir = 0; escapeDir < 8 && !escaped; escapeDir++)
                            {
                                var (ex, ey) = DirectionOffsets[escapeDir];
                                int escapeX = startX + ex;
                                int escapeY = startY + ey;
                                if (!terrain.IsWalkable(escapeX, escapeY)) continue;

                                await _characterService.SendWalkRequestAsync((byte)startX, (byte)startY, new[] { TranslateDirection(escapeDir) });
                                escaped = await WaitForWalkResultAsync(startX, startY, escapeX, escapeY, 1);
                                if (!escaped) await Task.Delay(600);
                            }

                            if (escaped)
                            {
                                _viewModel.AddLogMessage("🧭 Unstuck: salí de un lugar trabado.", LogLevel.Debug);
                                _logger.LogWarning("🧭 Unstuck from ({X},{Y}) after {Count} failed steps.", startX, startY, consecutiveFailures);
                                consecutiveFailures = 0;
                                continue;
                            }

                            _viewModel.AddLogMessage($"🧭 Trabado en ({startX},{startY}): ninguna dirección funciona.", LogLevel.Warning);

                            // Last resort: relog. The server puts the character back on a valid tile and
                            // the reconnect loop re-selects it; being stuck is worse than a quick reconnect.
                            if ((DateTime.UtcNow - _lastStuckRelogAt).TotalSeconds > 30)
                            {
                                _lastStuckRelogAt = DateTime.UtcNow;
                                _logger.LogWarning("🔌 Stuck at ({X},{Y}); forcing reconnect to unstick.", startX, startY);
                                _viewModel.AddLogMessage("🔌 Destrabando: reconectando...", LogLevel.Warning);
                                _ = _connectionManager.DisconnectAsync();
                            }

                            break;
                        }
                    }
                    else
                    {
                        consecutiveFailures = 0;

                        // Pace the next step: sending them at network speed makes the server's walk
                        // speed validation drop packets (the character looks stuck on a free tile).
                        var elapsed = (int)(DateTime.UtcNow - sentAt).TotalMilliseconds;
                        if (elapsed < stepPacingMs)
                        {
                            await Task.Delay(stepPacingMs - elapsed);
                        }
                    }
                }
            }
            finally
            {
                _isWalking = false;
                _walkGate.Release();
            }
        }

        /// <summary>
        /// Fallback walking for maps without a terrain file: one step at a time towards the target.
        /// </summary>
        private async Task WalkSimpleTowardsAsync(byte targetX, byte targetY)
        {
            _isWalking = true;
            try
            {
                for (int step = 0; step < 120; step++)
                {
                    if (_cancelMovement)
                    {
                        _cancelMovement = false;
                        break;
                    }

                    if (!IsInGame) break;
                    int dx = targetX - _characterState.PositionX;
                    int dy = targetY - _characterState.PositionY;
                    if (Math.Abs(dx) <= 1 && Math.Abs(dy) <= 1) break;

                    byte dir = GetDirectionToward(targetX, targetY);
                    var (ox, oy) = DirectionOffsets[dir];
                    byte startX = _characterState.PositionX;
                    byte startY = _characterState.PositionY;
                    await _characterService.SendWalkRequestAsync(startX, startY, new[] { TranslateDirection(dir) });
                    await Task.Delay(450);

                    if (_characterState.PositionX == startX && _characterState.PositionY == startY)
                    {
                        // Try a perpendicular direction to go around a wall.
                        byte altDir = (byte)((dir + 2) % 8);
                        await _characterService.SendWalkRequestAsync(startX, startY, new[] { TranslateDirection(altDir) });
                        await Task.Delay(450);
                    }
                }
            }
            finally
            {
                _isWalking = false;
            }
        }

        private static readonly (int Dx, int Dy)[] DirectionOffsets =
        {
            (-1, 0), (-1, 1), (0, 1), (1, 1), (1, 0), (1, -1), (0, -1), (-1, -1),
        };

        private async Task HandleWalkCommandAsync(string[] args)
        {
            if (!IsInGame) { _viewModel.AddLogMessage("Cannot walk - not in game.", LogLevel.Warning); return; }
            if (_isWalking) { _viewModel.AddLogMessage("🚶 Cannot walk - already walking.", LogLevel.Warning); return; }
            if (args.Length > 0)
            {
                var directions = args.Select(p => byte.TryParse(p, out byte dir) && dir <= 7 ? (byte?)dir : null).Where(d => d.HasValue).Select(d => d.Value).ToArray();
                if (directions.Length > 0)
                {
                    await StartWalkSequenceAsync(directions);
                }
                else { _viewModel.AddLogMessage("Invalid directions. Use numbers 0-7.", LogLevel.Warning); }
            }
            else { _viewModel.AddLogMessage("Usage: walk <dir1> [dir2] ... (0:W, 1:SW, 2:S, 3:SE, 4:E, 5:NE, 6:N, 7:NW)", LogLevel.Warning); }
        }

        private void SetPickupFilter(IEnumerable<string> terms)
        {
            _pickupFilter.Clear();
            foreach (var term in terms.Select(t => t.Trim()).Where(t => t.Length > 0))
                _pickupFilter.Add(term);
        }

        private string DescribePickupFilter()
        {
            if (_pickupFilter.Count == 0) return "all";
            return string.Join(",", _pickupFilter.OrderBy(x => x, StringComparer.OrdinalIgnoreCase));
        }

        private bool IsPickupAllowed(ItemScopeObject item)
        {
            if (_pickupFilter.Count == 0) return true;
            var desc = item.ItemDescription ?? string.Empty;
            foreach (var term in _pickupFilter)
            {
                if (term == "__none__") continue;
                if (PickupAliases.TryGetValue(term, out var patterns))
                {
                    if (patterns.Any(p => desc.Contains(p, StringComparison.OrdinalIgnoreCase))) return true;
                }
                else if (desc.Contains(term, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            return false;
        }

        private static readonly Dictionary<string, ushort> WarpAliases = new(StringComparer.OrdinalIgnoreCase)
        {
            ["arena"] = 1, ["lorencia"] = 2, ["noria"] = 3, ["devias"] = 4, ["devias2"] = 5, ["devias3"] = 6, ["devias4"] = 7,
            ["dungeon"] = 8, ["dungeon2"] = 9, ["dungeon3"] = 10, ["atlans"] = 11, ["atlans2"] = 12, ["atlans3"] = 13,
            ["lt1"] = 14, ["lt2"] = 15, ["lt3"] = 16, ["lt4"] = 17, ["lt5"] = 18, ["lt6"] = 19, ["lt7"] = 20,
            ["tarkan"] = 21, ["tarkan2"] = 22, ["icarus"] = 23, ["aida1"] = 25, ["aida2"] = 27,
            ["elveland"] = 31, ["elveland2"] = 32, ["elveland3"] = 43, ["karutan1"] = 46, ["karutan2"] = 47,
        };

        private async Task HandleWarpCommandAsync(string[] args)
        {
            if (!IsInGame) { _viewModel.AddLogMessage("Cannot warp - not in game.", LogLevel.Warning); return; }
            if (args.Length != 1)
            {
                _logger.LogInformation("Usage: warp <index|name>  (names: {Names})", string.Join(",", WarpAliases.Keys));
                return;
            }
            ushort index;
            if (!ushort.TryParse(args[0], out index))
            {
                if (!WarpAliases.TryGetValue(args[0], out index))
                {
                    _logger.LogWarning("Unknown warp alias '{Alias}'.", args[0]);
                    return;
                }
            }
            await _characterService.SendWarpCommandAsync(index);
        }

        private void HandlePickupFilterCommand(string[] args)
        {
            if (args.Length == 0)
            {
                _logger.LogInformation("PICKUPFILTER {Filter}", DescribePickupFilter());
                return;
            }
            if (args[0].Equals("all", StringComparison.OrdinalIgnoreCase))
            {
                SetPickupFilter(Array.Empty<string>());
            }
            else if (args[0].Equals("none", StringComparison.OrdinalIgnoreCase))
            {
                SetPickupFilter(new[] { "__none__" });
            }
            else
            {
                var terms = string.Join(' ', args).Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries);
                SetPickupFilter(terms);
            }
            _logger.LogInformation("PICKUPFILTER set to {Filter}", DescribePickupFilter());
        }

        /// <summary>Last quest monster kill info received from the server (quest index -> monster number -> kill count).</summary>
        private readonly Dictionary<byte, Dictionary<uint, uint>> _questKills = new();

        public void UpdateQuestKillInfo(byte result, byte questIndex, IEnumerable<(uint Monster, uint Count)> kills)
        {
            var dict = new Dictionary<uint, uint>();
            foreach (var (monster, count) in kills) dict[monster] = count;
            _questKills[questIndex] = dict;
            _logger.LogInformation("EVENT quest_kills result={Result} quest={Quest} entries={Entries}", result, questIndex, dict.Count);
        }

        /// <summary>Handles a server-side map change / teleport packet.</summary>
        public void HandleMapChanged(ushort mapId, byte x, byte y, bool isMapChange)
        {
            _characterState.UpdateMap(mapId);
            _characterState.UpdatePosition(x, y);
            if (isMapChange)
            {
                _scopeManager.ClearScope(false);
                _viewModel.ClearMapObjects(false);
                _viewModel.InvalidateTerrainOverlay(mapId);
                SeedKnownNpcPositions();
                _ = _characterService.SendClientReadyAfterMapChangeAsync();
            }
            _viewModel.UpdateCharacterStateDisplay();
            _viewModel.UpdateStatsDisplay();
            _logger.LogInformation("🗺️ Entered map: {MapName} ({MapId}) at ({X},{Y}).",
                MapDatabase.GetMapName(_characterState.MapId), _characterState.MapId, _characterState.PositionX, _characterState.PositionY);
        }

        /// <summary>
        /// Clears stale scope/map objects when (re-)entering the world, so a target left over from a
        /// previous connection can't trap the farm loop on a ghost monster that no longer exists.
        /// </summary>
        public void PrepareForWorldEntry()
        {
            _scopeManager.ClearScope(true);
            _viewModel.ClearMapObjects(true);
            _viewModel.InvalidateTerrainOverlay(_characterState.MapId);
        }

        /// <summary>Returns the name of a player seen in scope, if known.</summary>
        public string? GetPlayerNameById(ushort id)
        {
            return _scopeManager.GetKnownPlayerName(id);
        }

        /// <summary>Skills which are sent as AreaSkill (C3 1E) instead of TargetedSkill (C3 19).</summary>
        private static readonly HashSet<ushort> AreaSkillIds = new() { 5, 8, 9, 10, 12, 13, 14, 38, 39 };
        private byte _lastSkillAnimationCounter;

        /// <summary>Decides whether an incoming party invite should be auto-accepted.</summary>
        public bool ShouldAutoAcceptParty(ushort requesterId)
        {
            if (!PartyAutoAccept) return false;
            var name = GetPlayerNameById(requesterId);
            if (!string.IsNullOrEmpty(name) && _characterState.IsPartyMember(name)) return true;
            if (_partyAutoAcceptFrom.Count == 0) return true;
            if (string.IsNullOrEmpty(name)) return false;
            return _partyAutoAcceptFrom.Any(n => string.Equals(n, name, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>Called when a player enters visible scope; sends configured auto-whispers.</summary>
        public void NotifyPlayerSeen(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return;
            if (string.Equals(name, _characterState.Name, StringComparison.OrdinalIgnoreCase)) return;
            if (!_autoWhisper.TryGetValue(name, out var message)) return;
            lock (_autoWhisperLock)
            {
                if (_lastAutoWhisperAt.TryGetValue(name, out var last) &&
                    DateTime.UtcNow - last < TimeSpan.FromMinutes(10)) return;
                _lastAutoWhisperAt[name] = DateTime.UtcNow;
            }
            _logger.LogInformation("EVENT player_seen name={Name} auto_whisper=1", name);
            _ = Task.Run(async () =>
            {
                try
                {
                    await _characterService.SendWhisperAsync(name, message);
                    _logger.LogInformation("EVENT auto_whisper_sent to={Name}", name);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "💥 Auto-whisper to {Name} failed.", name);
                }
            });
        }

        private void WriteStateReport()
        {
            try
            {
                var inventory = _characterState.GetInventoryItems()
                    .Where(kv => kv.Value != null)
                    .Select(kv => new { slot = kv.Key, name = _characterState.GetItemName(kv.Value) })
                    .OrderBy(x => x.slot)
                    .ToList();
                var inventoryCounts = inventory
                    .GroupBy(x => x.name)
                    .ToDictionary(g => g.Key, g => g.Count());
                var nearbyPlayers = _scopeManager.GetScopeItems(ScopeObjectType.Player)
                    .OfType<PlayerScopeObject>()
                    .Select(p => new { name = p.Name, x = p.PositionX, y = p.PositionY, id = p.Id })
                    .ToList();
                var party = _characterState.PartyMembers
                    .Select(m => new { name = m.Name, x = m.X, y = m.Y, map = m.MapId })
                    .ToList();
                var report = new
                {
                    timestamp = DateTime.UtcNow.ToString("O"),
                    name = _characterState.Name,
                    @class = CharacterClassDatabase.GetClassName(_characterState.Class),
                    level = _characterState.Level,
                    masterLevel = _characterState.MasterLevel,
                    map = _characterState.MapId,
                    mapName = MapDatabase.GetMapName(_characterState.MapId),
                    x = _characterState.PositionX,
                    y = _characterState.PositionY,
                    hp = _characterState.CurrentHealth,
                    maxHp = _characterState.MaximumHealth,
                    mp = _characterState.CurrentMana,
                    maxMp = _characterState.MaximumMana,
                    zen = _characterState.InventoryZen,
                    exp = _characterState.Experience,
                    expNext = _characterState.ExperienceForNextLevel,
                    expIntoLevel = _characterState.ExperienceIntoLevel,
                    expForLevel = _characterState.ExperienceNeededForCurrentLevel,
                    expPercent = _characterState.ExperiencePercentage,
                    selectedSkill = SelectedSkillId,
                    pickupFilter = DescribePickupFilter(),
                    nearbyPlayers,
                    party,
                    questKills = _questKills.ToDictionary(
                        q => q.Key.ToString(),
                        q => q.Value.ToDictionary(kv => kv.Key.ToString(), kv => kv.Value)),
                    inventoryExpansion = _characterState.InventoryExpansionState,
                    inventoryCounts,
                    inventory,
                };
                var json = JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true });
                File.WriteAllText("/tmp/mucc_state.json", json);
                _logger.LogInformation("REPORT written name={Name} level={Level} map={Map} pos=({X},{Y}) hp={Hp}/{MaxHp} mp={Mp}/{MaxMp} zen={Zen} invSlots={Inv} party={Party} nearby={Nearby}",
                    _characterState.Name, _characterState.Level, _characterState.MapId, _characterState.PositionX, _characterState.PositionY,
                    _characterState.CurrentHealth, _characterState.MaximumHealth, _characterState.CurrentMana, _characterState.MaximumMana,
                    _characterState.InventoryZen, inventory.Count, party.Count, nearbyPlayers.Count);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "💥 Error writing state report.");
            }
        }

        private async Task HandlePickupCommandAsync(string[] args)
        {
            if (!IsInGame) { _viewModel.AddLogMessage("Cannot pickup - not in game.", LogLevel.Warning); return; }
            if (args.Length == 1)
            {
                ushort? targetItemIdRaw = null;
                string inputIdString = args[0];
                if (inputIdString.Equals("near", StringComparison.OrdinalIgnoreCase))
                {
                    targetItemIdRaw = _scopeManager.FindNearestPickupItemRawId(obj => obj is ItemScopeObject it && IsPickupAllowed(it));
                    if (!targetItemIdRaw.HasValue)
                    {
                        _viewModel.AddLogMessage("No nearby items found to pick up.", LogLevel.Information);
                        return;
                    }
                    string pickupTargetDesc = _scopeManager.TryGetScopeObjectName(targetItemIdRaw.Value, out var name) ? name : $"Item (RawID {targetItemIdRaw.Value:X4})";
                    _viewModel.AddLogMessage($"👜 Attempting to pick up nearest: {pickupTargetDesc ?? "Unknown"}...", LogLevel.Information);
                    await AttemptPickupWithRetryAsync(targetItemIdRaw.Value);
                }
                else if (ushort.TryParse(inputIdString, System.Globalization.NumberStyles.HexNumber, null, out ushort itemIdHexRaw))
                {
                    targetItemIdRaw = itemIdHexRaw;
                    _viewModel.AddLogMessage($"👜 Attempting to pick up Raw ID {targetItemIdRaw.Value:X4} (Hex)...", LogLevel.Information);
                    await SendPickupRequestAsync(targetItemIdRaw.Value);
                }
                else if (ushort.TryParse(inputIdString, out ushort itemIdDecRaw))
                {
                    targetItemIdRaw = itemIdDecRaw;
                    _viewModel.AddLogMessage($"👜 Attempting to pick up Raw ID {targetItemIdRaw.Value:X4} (Dec)...", LogLevel.Information);
                    await SendPickupRequestAsync(targetItemIdRaw.Value);
                }
                else { _viewModel.AddLogMessage($"Invalid pickup target '{inputIdString}'. Use 'near' or ID (hex/dec).", LogLevel.Warning); }
            }
            else { _viewModel.AddLogMessage("Usage: pickup <near | ItemID>", LogLevel.Warning); }
        }

        private void LogCurrentState()
        {
            _logger.LogInformation("STATE map={Map} pos=({X},{Y}) level={Level} exp={Exp}/{NextExp} hp={Hp}/{MaxHp} mp={Mp}/{MaxMp}",
                _characterState.MapId,
                _characterState.PositionX,
                _characterState.PositionY,
                _characterState.Level,
                _characterState.Experience,
                _characterState.ExperienceForNextLevel,
                _characterState.CurrentHealth,
                _characterState.MaximumHealth,
                _characterState.CurrentMana,
                _characterState.MaximumMana);
        }

        private void ListNearbyMonsters()
        {
            if (!IsInGame) { _viewModel.AddLogMessage("Cannot list monsters - not in game.", LogLevel.Warning); return; }
            var npcs = _scopeManager.GetScopeItems(ScopeObjectType.Npc)
                .OfType<NpcScopeObject>()
                .Where(n => n.PositionX != 0 || n.PositionY != 0)
                .Select(n => new
                {
                    n.Id,
                    n.TypeNumber,
                    n.Name,
                    n.PositionX,
                    n.PositionY,
                    Distance = Math.Sqrt(Math.Pow(n.PositionX - (int)_characterState.PositionX, 2) + Math.Pow(n.PositionY - (int)_characterState.PositionY, 2))
                })
                .OrderBy(n => n.Distance)
                .Take(15)
                .ToList();

            if (npcs.Count == 0) { _viewModel.AddLogMessage("No NPCs/monsters in scope.", LogLevel.Information); return; }
            _viewModel.AddLogMessage($"👾 Nearby objects ({npcs.Count}) around ({_characterState.PositionX},{_characterState.PositionY}):", LogLevel.Information);
            foreach (var n in npcs)
            {
                string dist = n.Distance.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture);
                _viewModel.AddLogMessage($"  ID {n.Id:X4} (dec {n.Id}) type {n.TypeNumber} '{n.Name}' at ({n.PositionX},{n.PositionY}) d={dist}", LogLevel.Information);
                _logger.LogInformation("MONSTER id={Id} dec={Dec} type={Type} name='{Name}' x={X} y={Y} d={D}",
                    n.Id, n.Id, n.TypeNumber, n.Name, n.PositionX, n.PositionY, dist);
            }
        }

        private async Task HandleAttackCommandAsync(string[] args)
        {
            if (!IsInGame) { _viewModel.AddLogMessage("Cannot attack - not in game.", LogLevel.Warning); return; }
            if (args.Length == 1 && ushort.TryParse(args[0], out ushort targetId))
            {
                byte direction = GetDirectionToTarget(targetId);
                _viewModel.AddLogMessage($"⚔️ Attacking target {targetId:X4} (dir {direction})...", LogLevel.Information);
                await _characterService.SendHitRequestAsync(targetId, 0, direction);
            }
            else { _viewModel.AddLogMessage("Usage: attack <targetId>", LogLevel.Warning); }
        }

        private async Task HandleTalkCommandAsync(string[] args)
        {
            if (!IsInGame) { _viewModel.AddLogMessage("Cannot talk - not in game.", LogLevel.Warning); return; }

            NpcScopeObject? target = null;
            if (args.Length == 1 && ushort.TryParse(args[0], out ushort npcId))
            {
                target = _scopeManager.GetScopeItems(ScopeObjectType.Npc)
                    .OfType<NpcScopeObject>()
                    .FirstOrDefault(o => o.Id == npcId || o.RawId == npcId);
            }
            else if (args.Length == 1 && args[0].Equals("near", StringComparison.OrdinalIgnoreCase))
            {
                target = FindNearestNpc(n => NpcDatabase.IsNpc(n.TypeNumber), 100);
            }

            if (target == null)
            {
                _viewModel.AddLogMessage("Usage: talk <npcId|near>  (see 'npc' for nearby NPCs)", LogLevel.Warning);
                return;
            }

            if (!await WalkNearAsync(target.PositionX, target.PositionY, 3.5))
            {
                _viewModel.AddLogMessage("🗨️ Could not get close enough to the NPC.", LogLevel.Warning);
                return;
            }

            await TalkToNpcAsync(target);
        }

        private static double DistanceTo(byte x, byte y, int fromX, int fromY)
            => Math.Sqrt(Math.Pow(x - fromX, 2) + Math.Pow(y - fromY, 2));

        private double DistanceTo(byte x, byte y)
            => DistanceTo(x, y, _characterState.PositionX, _characterState.PositionY);

        private NpcScopeObject? FindNearestNpc(Func<NpcScopeObject, bool> predicate, double maxDistance)
        {
            return _scopeManager.GetScopeItems(ScopeObjectType.Npc)
                .OfType<NpcScopeObject>()
                .Where(n => n.PositionX != 0 || n.PositionY != 0)
                .Where(predicate)
                .Select(n => new { Obj = n, Distance = DistanceTo(n.PositionX, n.PositionY) })
                .Where(x => x.Distance <= maxDistance)
                .OrderBy(x => x.Distance)
                .Select(x => x.Obj)
                .FirstOrDefault();
        }

        /// <summary>
        /// Finds a walkable tile next to the given one. The tile itself is never returned: standing on
        /// an NPC/item tile makes the server reject every following step.
        /// </summary>
        private (byte X, byte Y) FindStandCell(byte x, byte y)
        {
            var terrain = GetTerrain();
            if (terrain == null) return (x, y);

            for (int radius = 1; radius <= 4; radius++)
            {
                var candidates = new List<(int X, int Y)>();
                for (int dy = -radius; dy <= radius; dy++)
                {
                    for (int dx = -radius; dx <= radius; dx++)
                    {
                        if (Math.Abs(dx) != radius && Math.Abs(dy) != radius) continue;
                        int nx = x + dx;
                        int ny = y + dy;
                        if (nx is < 0 or > 255 || ny is < 0 or > 255) continue;
                        if (terrain.IsWalkable(nx, ny)) candidates.Add((nx, ny));
                    }
                }

                if (candidates.Count > 0)
                {
                    var best = candidates.OrderBy(c => DistanceTo((byte)c.X, (byte)c.Y)).First();
                    return ((byte)best.X, (byte)best.Y);
                }
            }

            return (x, y);
        }

        /// <summary>Walks until the character is within <paramref name="maxDistance"/> of the tile.</summary>
        private async Task<bool> WalkNearAsync(byte x, byte y, double maxDistance)
        {
            if (DistanceTo(x, y) <= maxDistance) return true;

            var (standX, standY) = FindStandCell(x, y);
            // When there is no terrain map FindStandCell returns the target itself; still walk to it.
            await WalkPathAsync(standX, standY);

            return DistanceTo(x, y) <= maxDistance + 1.0;
        }

        private async Task TalkToNpcAsync(NpcScopeObject npc)
        {
            string name = NpcDatabase.GetNpcName(npc.TypeNumber);
            _characterState.NpcWindowName = name;
            _characterState.StoreOpen = false;
            _characterState.NpcWindowType = 0xFF;
            _viewModel.AddLogMessage($"🗨️ Hablando con {name} (id {npc.Id:X4})...", LogLevel.Information);
            await _characterService.SendTalkToNpcAsync(npc.Id);

            if (await WaitUntilAsync(() => _characterState.StoreOpen, 5000))
            {
                string windowName = _characterState.NpcWindowType switch
                {
                    0 or 1 => "tienda",
                    2 => "vault",
                    3 => "chaos machine",
                    9 => "Lahap (joyas)",
                    _ => $"ventana {_characterState.NpcWindowType}",
                };
                _viewModel.AddLogMessage($"🛒 {name}: {windowName} abierta.", LogLevel.Information);

                if (_characterState.IsVaultWindow)
                {
                    _characterState.VaultLoaded = true;
                }
            }
            else
            {
                _viewModel.AddLogMessage($"🛒 {name} no abrió ninguna ventana (¿no es mercader?).", LogLevel.Warning);
            }
        }

        private void ListNearbyNpcs()
        {
            if (!IsInGame) { _viewModel.AddLogMessage("Cannot list NPCs - not in game.", LogLevel.Warning); return; }

            var list = _scopeManager.GetScopeItems(ScopeObjectType.Npc)
                .OfType<NpcScopeObject>()
                .Where(n => n.PositionX != 0 || n.PositionY != 0)
                .Select(n => new
                {
                    Npc = n,
                    Name = NpcDatabase.GetNpcName(n.TypeNumber),
                    Distance = DistanceTo(n.PositionX, n.PositionY),
                    IsNpc = NpcDatabase.IsNpc(n.TypeNumber),
                    IsMerchant = NpcDatabase.IsMerchant(n.TypeNumber),
                })
                .OrderBy(n => n.Distance)
                .ToList();

            if (list.Count == 0) { _viewModel.AddLogMessage("No NPCs in scope.", LogLevel.Information); return; }

            foreach (var n in list)
            {
                string kind = n.IsNpc ? (n.IsMerchant ? "MERCADER" : "NPC") : "monstruo";
                _viewModel.AddLogMessage(
                    $"  [{kind}] {n.Name} — id {n.Npc.Id:X4} ({n.Npc.Id}) tipo {n.Npc.TypeNumber} en ({n.Npc.PositionX},{n.Npc.PositionY}) d={n.Distance:0.0}",
                    n.IsNpc ? LogLevel.Information : LogLevel.Debug);
                _logger.LogInformation("NEAR [{Kind}] {Name} id={Id} type={Type} x={X} y={Y} d={D}",
                    kind, n.Name, n.Npc.Id, n.Npc.TypeNumber, n.Npc.PositionX, n.Npc.PositionY, n.Distance);
            }
        }

        private async Task<bool> OpenShopAsync()
        {
            if (_characterState.StoreOpen) return true;

            var npc = FindNearestNpc(n => NpcDatabase.IsMerchant(n.TypeNumber), 150);
            if (npc == null)
            {
                // Walk to the last known merchant position (NPCs don't move).
                (byte X, byte Y)? merchantPosition = null;
                foreach (ushort merchantType in new ushort[] { 255, 254, 253, 250, 248, 247, 246, 245, 244, 243 })
                {
                    merchantPosition = _scopeManager.GetKnownNpcPosition(merchantType);
                    if (merchantPosition != null) break;
                }

                if (merchantPosition != null)
                {
                    _viewModel.AddLogMessage("🛒 Caminando al mercader...", LogLevel.Information);
                    await WalkNearAsync(merchantPosition.Value.X, merchantPosition.Value.Y, 4.0);
                    npc = FindNearestNpc(n => NpcDatabase.IsMerchant(n.TypeNumber), 8.0);
                }
            }

            if (npc == null)
            {
                _viewModel.AddLogMessage("🛒 No hay mercader cerca. Acercate a uno y probá de nuevo (usá 'npc').", LogLevel.Warning);
                return false;
            }

            if (!await WalkNearAsync(npc.PositionX, npc.PositionY, 3.5))
            {
                _viewModel.AddLogMessage("🛒 No pude acercarme al mercader.", LogLevel.Warning);
                return false;
            }

            await TalkToNpcAsync(npc);
            return _characterState.StoreOpen;
        }

        private async Task HandleShopCommandAsync()
        {
            if (!IsInGame) { _viewModel.AddLogMessage("Cannot open shop - not in game.", LogLevel.Warning); return; }
            if (!await OpenShopAsync()) return;

            var items = _characterState.StoreItems;
            _viewModel.AddLogMessage($"🛒 Tienda abierta: {items.Count} items. Usá 'buy <slot>' para comprar y 'sell <slot>' / 'selljunk' para vender.", LogLevel.Information);
            foreach (var kv in items.OrderBy(k => k.Key))
            {
                _viewModel.AddLogMessage($"  #{kv.Key}: {_characterState.GetItemName(kv.Value)}", LogLevel.Debug);
            }
        }

        private bool IsJunkItem(byte[] data)
        {
            if (data == null || data.Length < 6) return false;

            byte group = (byte)(data[5] >> 4);
            if (group is >= 12 and <= 15) return false; // jewels, wings, rings, potions, boxes, scrolls

            var info = ItemCatalog.Get(data);
            if (info == null) return false; // unknown item: never sell automatically
            if (info.Kind is "hp" or "mp" or "jewel" or "box" or "wing") return false;

            // Never sell gear the character cannot comfortably use yet (those are the valuable drops).
            if (info.RequiredLevel > _characterState.Level + 3) return false;

            byte options = data[1];
            int level = (options & 0x78) >> 3;
            if (level >= 3) return false;
            if ((options & 0x04) != 0 || (options & 0x80) != 0) return false; // luck / skill
            if ((data[3] & 0xF0) != 0 || (data[4] & 0x0F) != 0) return false; // excellent options

            return true;
        }

        private async Task HandleSellJunkCommandAsync(string[] args)
        {
            if (!IsInGame) { _viewModel.AddLogMessage("Cannot sell - not in game.", LogLevel.Warning); return; }

            var candidates = _characterState.GetInventoryItems()
                .Where(kv => kv.Key >= 12 && kv.Value != null && IsJunkItem(kv.Value))
                .OrderBy(kv => kv.Key)
                .ToList();

            if (candidates.Count == 0)
            {
                _viewModel.AddLogMessage("💰 No hay items 'junk' para vender (se conservan joyas, pociones, +3 o mejores, Luck/Skill/Exc y gear de nivel alto).", LogLevel.Information);
                return;
            }

            bool confirm = args.Length >= 1 && args[0].Equals("confirm", StringComparison.OrdinalIgnoreCase);
            if (!confirm)
            {
                _viewModel.AddLogMessage($"💰 Se venderían {candidates.Count} items. Usá 'selljunk confirm' para ejecutar:", LogLevel.Information);
                foreach (var kv in candidates)
                {
                    _viewModel.AddLogMessage($"  · {_characterState.GetItemName(kv.Value)} (slot {kv.Key})", LogLevel.Information);
                }
                return;
            }

            if (!await OpenShopAsync()) return;

            _viewModel.AddLogMessage($"💰 Vendiendo {candidates.Count} items al mercader...", LogLevel.Information);
            foreach (var kv in candidates)
            {
                string name = _characterState.GetItemName(kv.Value);
                await _characterService.SendSellItemToNpcAsync(kv.Key);
                _viewModel.AddLogMessage($"  → {name} (slot {kv.Key})", LogLevel.Information);
                await Task.Delay(350);
            }
        }

        private async Task<NpcScopeObject?> OpenVaultAsync()
        {
            if (_characterState.StoreOpen && _characterState.IsVaultWindow) return null; // already open

            // Warehouse keepers: 'Safety Guardian' (240) / 241. If it is out of scope, walk to its
            // last known position (NPCs are static).
            var npc = FindNearestNpc(n => n.TypeNumber is 240 or 241, 150);
            if (npc == null)
            {
                var known = _scopeManager.GetKnownNpcPosition(240) ?? _scopeManager.GetKnownNpcPosition(241);
                if (known != null)
                {
                    _viewModel.AddLogMessage("🏦 Caminando al vault keeper...", LogLevel.Information);
                    await WalkNearAsync(known.Value.X, known.Value.Y, 4.0);
                    npc = FindNearestNpc(n => n.TypeNumber is 240 or 241, 8.0);
                }
            }

            if (npc == null)
            {
                _viewModel.AddLogMessage("🏦 No hay vault keeper cerca (Safety Guardian). Acercate y probá de nuevo.", LogLevel.Warning);
                return null;
            }

            if (!await WalkNearAsync(npc.PositionX, npc.PositionY, 3.5))
            {
                _viewModel.AddLogMessage("🏦 No pude acercarme al vault keeper.", LogLevel.Warning);
                return null;
            }

            await TalkToNpcAsync(npc);

            if (!_characterState.IsVaultWindow)
            {
                _viewModel.AddLogMessage("🏦 El NPC no abrió el vault.", LogLevel.Warning);
                return null;
            }

            _characterState.VaultLoaded = true;
            return npc;
        }

        private async Task HandleVaultCommandAsync(string[] args)
        {
            if (!IsInGame) { _viewModel.AddLogMessage("Cannot open vault - not in game.", LogLevel.Warning); return; }
            var opened = await OpenVaultAsync();
            if (!(opened != null || (_characterState.StoreOpen && _characterState.IsVaultWindow)))
            {
                return;
            }

            var items = _characterState.VaultItems;
            _viewModel.AddLogMessage($"🏦 Vault: {items.Count} items, {_characterState.VaultZen:N0} zen.", LogLevel.Information);
            _logger.LogInformation("VAULT items={Count} zen={Zen}", items.Count, _characterState.VaultZen);
            foreach (var kv in items.OrderBy(k => k.Key))
            {
                _viewModel.AddLogMessage($"  #{kv.Key}: {_characterState.GetItemName(kv.Value)}", LogLevel.Information);
                _logger.LogInformation("VAULT slot={Slot} item={Item}", kv.Key, _characterState.GetItemName(kv.Value));
            }
        }

        private async Task HandleDepositCommandAsync(string[] args)
        {
            if (!IsInGame) { _viewModel.AddLogMessage("Cannot deposit - not in game.", LogLevel.Warning); return; }
            if (args.Length != 1 || !byte.TryParse(args[0], out byte slot))
            {
                _viewModel.AddLogMessage("Usage: deposit <inventorySlot>   (abre el vault si hace falta)", LogLevel.Warning);
                return;
            }

            if (!(await OpenVaultAsync() != null || (_characterState.StoreOpen && _characterState.IsVaultWindow)))
            {
                return;
            }

            var data = _characterState.GetInventoryItems().GetValueOrDefault(slot);
            if (data == null) { _viewModel.AddLogMessage($"No item in inventory slot {slot}.", LogLevel.Warning); return; }

            byte vaultSlot = FindFreeVaultSlot();
            await MoveItemAsync(0, slot, data, 2, vaultSlot);
            _viewModel.AddLogMessage($"🏦 Guardando {_characterState.GetItemName(data)} (slot {slot}) en el vault (slot {vaultSlot})...", LogLevel.Information);
        }

        private async Task HandleWithdrawCommandAsync(string[] args)
        {
            if (!IsInGame) { _viewModel.AddLogMessage("Cannot withdraw - not in game.", LogLevel.Warning); return; }
            if (args.Length != 1 || !byte.TryParse(args[0], out byte slot))
            {
                _viewModel.AddLogMessage("Usage: withdraw <vaultSlot>", LogLevel.Warning);
                return;
            }

            if (!(await OpenVaultAsync() != null || (_characterState.StoreOpen && _characterState.IsVaultWindow)))
            {
                return;
            }

            var data = _characterState.VaultItems.GetValueOrDefault(slot);
            if (data == null) { _viewModel.AddLogMessage($"No item in vault slot {slot}.", LogLevel.Warning); return; }

            byte inventorySlot = FindFreeInventorySlot() ?? 12;
            await MoveItemAsync(2, slot, data, 0, inventorySlot);
            _viewModel.AddLogMessage($"🏦 Retirando {_characterState.GetItemName(data)} (vault slot {slot}) a inventario {inventorySlot}...", LogLevel.Information);
        }

        private async Task HandleChaosCommandAsync(string[] args)
        {
            if (!IsInGame) { _viewModel.AddLogMessage("Cannot open chaos machine - not in game.", LogLevel.Warning); return; }

            if (args.Length == 0)
            {
                _viewModel.AddLogMessage("Uso: chaos               → abre la máquina del caos", LogLevel.Warning);
                _viewModel.AddLogMessage("     chaos <tipo> confirm → ejecuta la mezcla (consume items)", LogLevel.Warning);
                _viewModel.AddLogMessage("  Tipos: 1=Chaos Weapon, 3..5/+22/+23/+49/+50=subir nivel, 6=Fruit, 41=Jewel of Harmony", LogLevel.Warning);
                return;
            }

            if (!_characterState.IsChaosMachineWindow)
            {
                var npc = FindNearestNpc(n => n.TypeNumber is 238 or 243, 30);
                if (npc == null)
                {
                    // Walk to the last known position of the Chaos Goblin / Eo, if we saw it before.
                    var known = _scopeManager.GetKnownNpcPosition(238) ?? _scopeManager.GetKnownNpcPosition(243);
                    if (known != null)
                    {
                        _viewModel.AddLogMessage("⚗️ Caminando a la Chaos Machine...", LogLevel.Information);
                        await WalkNearAsync(known.Value.X, known.Value.Y, 4.0);
                        npc = FindNearestNpc(n => n.TypeNumber is 238 or 243, 8);
                    }
                }

                if (npc == null)
                {
                    _viewModel.AddLogMessage("⚗️ No encontré la Chaos Machine (Chaos Goblin 238 / Eo 243). Acercate a ella y probá de nuevo.", LogLevel.Warning);
                    return;
                }

                await WalkNearAsync(npc.PositionX, npc.PositionY, 3.5);
                await TalkToNpcAsync(npc);
            }

            if (args.Length >= 2 && byte.TryParse(args[0], out byte mixType) && args[1].Equals("confirm", StringComparison.OrdinalIgnoreCase))
            {
                if (!_characterState.IsChaosMachineWindow)
                {
                    _viewModel.AddLogMessage("⚗️ La Chaos Machine no está abierta.", LogLevel.Warning);
                    return;
                }

                await _characterService.SendChaosMachineMixAsync(mixType);
                _viewModel.AddLogMessage($"⚗️ Mezcla {mixType} enviada.", LogLevel.Information);
                return;
            }

            _viewModel.AddLogMessage(_characterState.IsChaosMachineWindow
                ? "⚗️ Chaos Machine abierta. Poné los items en la máquina y usá 'chaos <tipo> confirm'."
                : "⚗️ No se pudo abrir la Chaos Machine.", LogLevel.Information);
        }

        private async Task HandleJewelMixCommandAsync(string[] args)
        {
            if (!IsInGame) { _viewModel.AddLogMessage("Cannot mix jewels - not in game.", LogLevel.Warning); return; }

            if (!_characterState.IsLahapWindow)
            {
                var npc = FindNearestNpc(n => n.TypeNumber == 256, 30); // Lahap = 256
                if (npc == null)
                {
                    var known = _scopeManager.GetKnownNpcPosition(256);
                    if (known != null)
                    {
                        _viewModel.AddLogMessage("💎 Caminando a Lahap...", LogLevel.Information);
                        await WalkNearAsync(known.Value.X, known.Value.Y, 4.0);
                        npc = FindNearestNpc(n => n.TypeNumber == 256, 8);
                    }
                }

                if (npc != null)
                {
                    await WalkNearAsync(npc.PositionX, npc.PositionY, 3.5);
                    await TalkToNpcAsync(npc);
                }
            }

            if (!_characterState.IsLahapWindow)
            {
                _viewModel.AddLogMessage("💎 Lahap no está abierto. Acercate a Lahap (Noria) y hablá primero.", LogLevel.Warning);
                return;
            }

            var types = new Dictionary<string, byte>(StringComparer.OrdinalIgnoreCase)
            {
                ["bless"] = 0, ["soul"] = 1, ["life"] = 2, ["creation"] = 3,
                ["guardian"] = 4, ["gemstone"] = 5, ["harmony"] = 6, ["chaos"] = 7,
            };

            if (args.Length == 2 && types.TryGetValue(args[0], out byte itemType) && byte.TryParse(args[1], out byte stack) && stack is 10 or 20 or 30)
            {
                byte stackCode = (byte)(stack == 10 ? 0 : stack == 20 ? 1 : 2);
                await _characterService.SendLahapJewelMixAsync(0, itemType, stackCode, 0xFF);
                _viewModel.AddLogMessage($"💎 Mezclando 10x{stack / 10} {args[0]}...", LogLevel.Information);
            }
            else if (args.Length == 2 && args[0].Equals("unmix", StringComparison.OrdinalIgnoreCase) && byte.TryParse(args[1], out byte sourceSlot))
            {
                // The server identifies which jewel mix is being unmixed from itemType, so infer it
                // from the packed jewel in the source slot instead of always sending 0 (Bless).
                var packedData = _characterState.GetInventoryItems().GetValueOrDefault(sourceSlot);
                if (packedData == null || packedData.Length < 6)
                {
                    _viewModel.AddLogMessage($"💎 No hay item en el slot {sourceSlot}.", LogLevel.Warning);
                    return;
                }

                byte unmixType = 0;
                if ((byte)(packedData[5] >> 4) == 12)
                {
                    unmixType = packedData[0] switch
                    {
                        30 => 0,  // Bless
                        31 => 1,  // Soul
                        136 => 2, // Life
                        137 => 3, // Creation
                        138 => 4, // Guardian
                        139 => 5, // Gemstone
                        140 => 6, // Harmony
                        141 => 7, // Chaos
                        142 => 8, // Lower refine stone
                        143 => 9, // Higher refine stone
                        _ => 0,
                    };
                }

                await _characterService.SendLahapJewelMixAsync(1, unmixType, 0, sourceSlot);
                _viewModel.AddLogMessage($"💎 Deshaciendo stack del slot {sourceSlot} (tipo {unmixType})...", LogLevel.Information);
            }
            else
            {
                _viewModel.AddLogMessage("Uso: jewelmix <bless|soul|life|creation|guardian|harmony|chaos> <10|20|30>", LogLevel.Warning);
                _viewModel.AddLogMessage("     jewelmix unmix <slot>", LogLevel.Warning);
            }
        }

        private async Task HandleEngageNearCommandAsync()
        {
            if (!IsInGame) { _viewModel.AddLogMessage("Cannot attack - not in game.", LogLevel.Warning); return; }
            var target = FindNearestMonster(SelectedSkillId > 0 ? 8.0 : 3.0);
            if (target == null) { _viewModel.AddLogMessage("No monster in range.", LogLevel.Information); return; }
            await AttackTargetAsync(target);
        }

        private async Task HandleEngageCommandAsync(string[] args)
        {
            _cancelMovement = false;
            if (!IsInGame) { _viewModel.AddLogMessage("Cannot attack - not in game.", LogLevel.Warning); return; }
            if (args.Length != 1 || !ushort.TryParse(args[0], out ushort id))
            {
                _viewModel.AddLogMessage("Usage: engage <targetId>", LogLevel.Warning);
                return;
            }

            var target = _scopeManager.GetScopeItems(ScopeObjectType.Npc)
                .OfType<NpcScopeObject>()
                .FirstOrDefault(n => n.Id == id || n.RawId == id);

            if (target == null) { _viewModel.AddLogMessage($"Target {id} is not in scope.", LogLevel.Warning); return; }

            string name = NpcDatabase.GetNpcName(target.TypeNumber);
            string mode = args.Length >= 2 ? args[1].ToLowerInvariant() : string.Empty;
            if (mode == "skill" && SelectedSkillId == 0)
            {
                _viewModel.AddLogMessage("✨ No hay skill seleccionada. Elegí una en el combo del mapa o usá 'setskill <id>'.", LogLevel.Warning);
                return;
            }

            double range = mode == "basic" ? 1.8 : (SelectedSkillId > 0 ? 2.5 : 1.8);
            _viewModel.AddLogMessage($"🎯 Enganching {name} (id {target.Id:X4})...", LogLevel.Information);
            await WalkNearAsync(target.PositionX, target.PositionY, range);

            if (!IsInGame) return;

            if (mode == "basic")
            {
                await _characterService.SendHitRequestAsync(target.Id, 0, GetDirectionToward(target.PositionX, target.PositionY));
            }
            else if (mode == "skill")
            {
                await _characterService.SendTargetedSkillAsync(SelectedSkillId, target.Id);
            }
            else
            {
                await AttackTargetAsync(target);
            }
        }

        /// <summary>Attacks the target with the selected skill, or the basic hit when none is selected.</summary>
        private async Task AttackTargetAsync(NpcScopeObject target)
        {
            byte direction = GetDirectionToward(target.PositionX, target.PositionY);
            if (SelectedSkillId > 0)
            {
                if (AreaSkillIds.Contains(SelectedSkillId))
                {
                    byte rotation = (byte)(((direction * 45.0) / 360.0 * 255.0) % 256);
                    _lastSkillAnimationCounter++;
                    await _characterService.SendAreaSkillAsync(SelectedSkillId, target.PositionX, target.PositionY, rotation, target.Id, _lastSkillAnimationCounter);
                }
                else
                {
                    await _characterService.SendTargetedSkillAsync(SelectedSkillId, target.Id);
                }
            }
            else
            {
                await _characterService.SendHitRequestAsync(target.Id, 0, direction);
            }
        }

        private async Task HandleMoveItemCommandAsync(string[] args)
        {
            if (!IsInGame) { _viewModel.AddLogMessage("Cannot move item - not in game.", LogLevel.Warning); return; }
            if (args.Length != 2 || !byte.TryParse(args[0], out byte fromSlot) || !byte.TryParse(args[1], out byte toSlot))
            {
                _viewModel.AddLogMessage("Usage: moveitem <fromSlot> <toSlot>", LogLevel.Warning);
                return;
            }
            var items = _characterState.GetInventoryItems();
            if (!items.TryGetValue(fromSlot, out var itemData) || itemData == null)
            {
                _viewModel.AddLogMessage($"No item at inventory slot {fromSlot}.", LogLevel.Warning);
                return;
            }
            await MoveItemAsync(0, fromSlot, itemData, 0, toSlot);
        }

        private async Task HandleDropCommandAsync(string[] args)
        {
            if (!IsInGame) { _viewModel.AddLogMessage("Cannot drop - not in game.", LogLevel.Warning); return; }
            if (args.Length < 1 || !byte.TryParse(args[0], out byte slot))
            {
                _viewModel.AddLogMessage("Usage: drop <inventorySlot> [x y]", LogLevel.Warning);
                return;
            }
            if (!_characterState.GetInventoryItems().ContainsKey(slot))
            {
                _viewModel.AddLogMessage($"No item at inventory slot {slot}.", LogLevel.Warning);
                return;
            }

            byte x = _characterState.PositionX;
            byte y = _characterState.PositionY;
            if (args.Length >= 3 && byte.TryParse(args[1], out byte tx) && byte.TryParse(args[2], out byte ty))
            {
                x = tx; y = ty;
            }

            await _characterService.SendDropItemAsync(x, y, slot);
            _viewModel.AddLogMessage($"🗑️ Dropping slot {slot} at ({x},{y}).", LogLevel.Information);
        }

        private void HandleItemInfoCommand(string[] args)
        {
            if (args.Length != 1 || !byte.TryParse(args[0], out byte slot))
            {
                _viewModel.AddLogMessage("Usage: item <inventorySlot>", LogLevel.Warning);
                return;
            }
            var items = _characterState.GetInventoryItems();
            if (!items.TryGetValue(slot, out var data) || data == null)
            {
                _viewModel.AddLogMessage($"No item at slot {slot}.", LogLevel.Warning);
                return;
            }
            byte group = data.Length >= 6 ? (byte)(data[5] >> 4) : (byte)0;
            short id = data.Length >= 1 ? data[0] : (short)0;
            string name = ItemDatabase.GetItemName(data) ?? "unknown";
            _logger.LogInformation("ITEM slot={Slot} group={Group} id={Id} name='{Name}' hex={Hex}",
                slot, group, id, name, Convert.ToHexString(data));
        }

        private static readonly string[] EquipmentSlotNames =
        {
            "Weapon", "Shield", "Helm", "Armor", "Pants", "Gloves", "Boots", "Wings", "Pet", "Pendant", "Ring1", "Ring2"
        };

        private void HandleEquipmentCommand()
        {
            var items = _characterState.GetInventoryItems();
            for (byte slot = 0; slot < EquipmentSlotNames.Length; slot++)
            {
                string label = EquipmentSlotNames[slot];
                if (items.TryGetValue(slot, out var data) && data != null)
                {
                    _logger.LogInformation("EQUIP {Slot} {Label}: {Item}", slot, label, _characterState.GetItemName(data));
                }
                else
                {
                    _logger.LogInformation("EQUIP {Slot} {Label}: (empty)", slot, label);
                }
            }
        }

        private void HandleStoreCommand()
        {
            var items = _characterState.StoreItems;
            if (items.Count == 0)
            {
                _viewModel.AddLogMessage("🛒 No store loaded. Talk to a merchant first.", LogLevel.Information);
                return;
            }
            _logger.LogInformation("STORE window={Window} items={Count}", _characterState.StoreWindowType, items.Count);
            foreach (var kv in items.OrderBy(k => k.Key))
            {
                _logger.LogInformation("STORE slot={Slot} item={Item}", kv.Key, ItemDatabase.GetItemName(kv.Value) ?? "Unknown");
            }
        }

        private async Task HandleBuffCommandAsync()
        {
            if (!IsInGame) { _viewModel.AddLogMessage("Cannot request buff - not in game.", LogLevel.Warning); return; }

            var elf = _scopeManager.GetScopeItems(ScopeObjectType.Npc)
                .OfType<NpcScopeObject>()
                .Where(n => n.TypeNumber == 257)
                .Select(n => new
                {
                    Npc = n,
                    Distance = Math.Sqrt(Math.Pow(n.PositionX - (int)_characterState.PositionX, 2) + Math.Pow(n.PositionY - (int)_characterState.PositionY, 2))
                })
                .OrderBy(x => x.Distance)
                .FirstOrDefault();

            if (elf == null)
            {
                _viewModel.AddLogMessage("🧝 No Elf Soldier (type 257) in range.", LogLevel.Warning);
                return;
            }

            if (elf.Distance > 3.0)
            {
                _viewModel.AddLogMessage($"🧝 Walking to Elf Soldier at ({elf.Npc.PositionX},{elf.Npc.PositionY})...", LogLevel.Information);
                await WalkPathAsync(elf.Npc.PositionX, elf.Npc.PositionY);
            }

            await _characterService.SendTalkToNpcAsync(elf.Npc.Id);
            _viewModel.AddLogMessage("🧝 Asked the Elf Soldier for the buff.", LogLevel.Information);
        }

        private void HandleConfigCommand()
        {
            _logger.LogInformation("CONFIG hppot={Hp}% mppot={Mp}% attack={Atk} chase={Chase} pickup={Pickup} | pickup={PickupOn} potion={PotOn} roam={RoamOn}",
                _hpPotionPercent, _mpPotionPercent, _attackRange, _chaseRange, _pickupRange,
                _viewModel.HelperPickup, _viewModel.HelperPotion, _viewModel.HelperRoam);
        }

        private void HandleSetCommand(string[] args)
        {
            if (args.Length != 2)
            {
                _viewModel.AddLogMessage("Usage: set <hppot|mppot|attack|chase|pickup> <value>", LogLevel.Warning);
                return;
            }

            string key = args[0].ToLowerInvariant();
            if (int.TryParse(args[1], out int intValue))
            {
                switch (key)
                {
                    case "hppot": _hpPotionPercent = Math.Clamp(intValue, 1, 99); break;
                    case "mppot": _mpPotionPercent = Math.Clamp(intValue, 1, 99); break;
                    case "attack": _attackRange = Math.Clamp(intValue, 1, 10); break;
                    case "chase": _chaseRange = Math.Clamp(intValue, 1, 30); break;
                    case "pickup": _pickupRange = Math.Clamp(intValue, 0, 10); break;
                    default: _viewModel.AddLogMessage($"Unknown setting '{key}'.", LogLevel.Warning); return;
                }
            }
            else if (double.TryParse(args[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double dblValue))
            {
                switch (key)
                {
                    case "attack": _attackRange = Math.Clamp(dblValue, 1.0, 10.0); break;
                    case "chase": _chaseRange = Math.Clamp(dblValue, 1.0, 30.0); break;
                    case "pickup": _pickupRange = Math.Clamp(dblValue, 0.0, 10.0); break;
                    default: _viewModel.AddLogMessage($"Unknown setting '{key}'.", LogLevel.Warning); return;
                }
            }
            else
            {
                _viewModel.AddLogMessage("Invalid value.", LogLevel.Warning);
                return;
            }

            HandleConfigCommand();
        }

        private void HandlePartyCommand()
        {
            var members = _characterState.PartyMembers;
            if (members.Count == 0)
            {
                _viewModel.AddLogMessage("👥 No party members known.", LogLevel.Information);
                return;
            }
            foreach (var m in members.OrderBy(m => m.Index))
            {
                _logger.LogInformation("PARTY name='{Name}' idx={Index} map={Map} pos=({X},{Y}) hp={Hp}/{MaxHp}",
                    m.Name, m.Index, m.MapId, m.X, m.Y, m.Health, m.MaximumHealth);
            }
        }

        // --- Inventory / equipment / trade commands ---

        /// <summary>
        /// Handles a click on the map: if a monster is near the clicked tile, walk to it and attack;
        /// otherwise walk to the clicked tile using A* pathfinding.
        /// </summary>
        public async Task MapClickAsync(byte tileX, byte tileY)
        {
            if (!IsInGame) { _viewModel.AddLogMessage("Cannot move - not in game.", LogLevel.Warning); return; }

            if (_isWalking)
            {
                _cancelMovement = true;
                for (int i = 0; i < 40 && _isWalking; i++)
                {
                    await Task.Delay(50);
                }
            }

            _cancelMovement = false;

            // 1) Item (or zen) under the click: walk next to it and pick it up.
            var item = _scopeManager.GetScopeItems(ScopeObjectType.Item)
                .OfType<ItemScopeObject>()
                .Where(IsPickupAllowed)
                .Where(i => Math.Abs(i.PositionX - tileX) <= 1 && Math.Abs(i.PositionY - tileY) <= 1)
                .OrderBy(i => DistanceTo(i.PositionX, i.PositionY))
                .FirstOrDefault();

            if (item != null)
            {
                _viewModel.AddLogMessage($"🖱️ Item {item.ItemDescription} en ({item.PositionX},{item.PositionY}); yendo a levantarlo.", LogLevel.Information);
                await WalkNearAsync(item.PositionX, item.PositionY, 1.6);
                await SendPickupRequestAsync(item.RawId);
                return;
            }

            var money = _scopeManager.GetScopeItems(ScopeObjectType.Money)
                .OfType<MoneyScopeObject>()
                .Where(m => Math.Abs(m.PositionX - tileX) <= 1 && Math.Abs(m.PositionY - tileY) <= 1)
                .OrderBy(m => DistanceTo(m.PositionX, m.PositionY))
                .FirstOrDefault();

            if (money != null)
            {
                await WalkNearAsync(money.PositionX, money.PositionY, 1.6);
                await SendPickupRequestAsync(money.RawId);
                return;
            }

            // 2) Monster under the click: walk into range and attack (skill if one is selected).
            var monster = _scopeManager.GetScopeItems(ScopeObjectType.Npc)
                .OfType<NpcScopeObject>()
                .Where(n => !NpcDatabase.IsNpc(n.TypeNumber))
                .Where(n => n.PositionX != 0 || n.PositionY != 0)
                .Where(n => Math.Abs(n.PositionX - tileX) <= 2 && Math.Abs(n.PositionY - tileY) <= 2)
                .OrderBy(n => Math.Abs(n.PositionX - tileX) + Math.Abs(n.PositionY - tileY))
                .FirstOrDefault();

            if (monster != null)
            {
                _viewModel.AddLogMessage($"🎯 {NpcDatabase.GetNpcName(monster.TypeNumber)} en ({monster.PositionX},{monster.PositionY}) — atacando.", LogLevel.Information);
                await WalkNearAsync(monster.PositionX, monster.PositionY, SelectedSkillId > 0 ? 2.5 : 1.8);
                if (IsInGame) await AttackTargetAsync(monster);
                return;
            }

            // 3) NPC under the click: walk next to it and talk.
            var npc = _scopeManager.GetScopeItems(ScopeObjectType.Npc)
                .OfType<NpcScopeObject>()
                .Where(n => NpcDatabase.IsNpc(n.TypeNumber))
                .Where(n => Math.Abs(n.PositionX - tileX) <= 2 && Math.Abs(n.PositionY - tileY) <= 2)
                .OrderBy(n => Math.Abs(n.PositionX - tileX) + Math.Abs(n.PositionY - tileY))
                .FirstOrDefault();

            if (npc != null)
            {
                await WalkNearAsync(npc.PositionX, npc.PositionY, 3.5);
                await TalkToNpcAsync(npc);
                return;
            }

            _viewModel.AddLogMessage($"🚶 Walking to ({tileX},{tileY})...", LogLevel.Information);
            await WalkPathAsync(tileX, tileY);
        }

        private async Task<bool> TryPickupNearbyAsync(double maxDistance)
        {
            var now = DateTime.UtcNow;
            var candidate = _scopeManager.GetScopeItems(ScopeObjectType.Item)
                .OfType<ItemScopeObject>()
                .Where(IsPickupAllowed)
                .Where(i => i.PositionX != 0 || i.PositionY != 0)
                .Where(i => !_pickupBlockedUntil.TryGetValue(i.RawId, out var blockedUntil) || blockedUntil <= now)
                .Select(i => new
                {
                    Item = i,
                    Distance = Math.Sqrt(Math.Pow(i.PositionX - (int)_characterState.PositionX, 2) + Math.Pow(i.PositionY - (int)_characterState.PositionY, 2))
                })
                .Where(x => x.Distance <= maxDistance)
                .OrderBy(x => x.Distance)
                .FirstOrDefault();

            if (candidate == null) return false;

            PickupHandled = false;
            LastPickupSucceeded = false;
            await SendPickupRequestAsync(candidate.Item.RawId);
            for (int i = 0; i < 8 && !PickupHandled; i++)
            {
                await Task.Delay(60);
            }
            if (PickupHandled && LastPickupSucceeded)
            {
                _pickupBlockedUntil.Remove(candidate.Item.RawId);
                _logger.LogInformation("👜 Helper pickup {Item} at ({X},{Y}) d={D:0.0}",
                    candidate.Item.ItemDescription, candidate.Item.PositionX, candidate.Item.PositionY, candidate.Distance);
                return true;
            }
            // Failed (too far, owned by someone else, inventory full, ...): don't spin on the same item.
            _pickupBlockedUntil[candidate.Item.RawId] = DateTime.UtcNow.AddSeconds(10);
            _logger.LogDebug("👜 Helper pickup skipped {Item} at ({X},{Y}) d={D:0.0} (failed)",
                candidate.Item.ItemDescription, candidate.Item.PositionX, candidate.Item.PositionY, candidate.Distance);
            return false;
        }

        private void HandleInventoryCommand()
        {
            if (!IsInGame) { _viewModel.AddLogMessage("Cannot list inventory - not in game.", LogLevel.Warning); return; }

            var items = _characterState.GetInventoryItems();
            foreach (var kv in items.OrderBy(k => k.Key))
            {
                var (w, h) = ItemSizes.Get(kv.Value);
                _logger.LogInformation("INV slot={Slot} size={W}x{H} {Name} {Details}",
                    kv.Key, w, h, _characterState.GetItemName(kv.Value), _characterState.GetItemDetails(kv.Value).Trim());
            }
        }

        private static byte? GetEquipmentSlotForItem(byte[] itemData)
        {
            if (itemData.Length < 6) return null;
            byte group = (byte)(itemData[5] >> 4);
            return group switch
            {
                0 or 1 or 2 or 3 or 4 or 5 => 0, // weapons
                6 => 1,   // shield
                7 => 2,   // helm
                8 => 3,   // armor
                9 => 4,   // pants
                10 => 5,  // gloves
                11 => 6,  // boots
                12 => 7,  // wings
                _ => null
            };
        }

        private byte? FindFreeInventorySlot()
        {
            var items = _characterState.GetInventoryItems();
            var occupied = new HashSet<int>();

            foreach (var kv in items)
            {
                if (kv.Value == null) continue;
                var (w, h) = ItemSizes.Get(kv.Value);
                int col = kv.Key % 8;
                int row = kv.Key / 8;
                for (int dy = 0; dy < h; dy++)
                {
                    for (int dx = 0; dx < w; dx++)
                    {
                        occupied.Add((row + dy) * 8 + (col + dx));
                    }
                }
            }

            for (byte slot = 12; slot <= 75; slot++)
            {
                if (!occupied.Contains(slot)) return slot;
            }
            return null;
        }

        private byte FindFreeVaultSlot()
        {
            var items = _characterState.VaultItems;
            var occupied = new HashSet<int>();
            foreach (var kv in items)
            {
                if (kv.Value == null) continue;
                var (w, h) = ItemSizes.Get(kv.Value);
                int col = kv.Key % 8;
                int row = kv.Key / 8;
                for (int dy = 0; dy < h; dy++)
                {
                    for (int dx = 0; dx < w; dx++)
                    {
                        occupied.Add((row + dy) * 8 + (col + dx));
                    }
                }
            }

            for (byte slot = 0; slot < 96; slot++)
            {
                if (!occupied.Contains(slot)) return slot;
            }
            return 0;
        }

        private byte? FindPotionSlot(bool mana)
        {
            var items = _characterState.GetInventoryItems();
            foreach (var kv in items.Where(kv => kv.Key >= 12 && kv.Value.Length >= 6).OrderBy(kv => kv.Key))
            {
                var info = ItemCatalog.Get(kv.Value);
                if (info == null) continue;
                if (mana ? info.Kind == "mp" : info.Kind == "hp") return kv.Key;
            }
            return null;
        }

        private async Task MoveItemAsync(byte fromStorage, byte fromSlot, byte[] itemData, byte toStorage, byte toSlot)
        {
            _characterState.EnqueueItemMove(new CharacterState.PendingItemMove(fromStorage, fromSlot, toStorage, toSlot));
            await _characterService.SendItemMoveAsync(fromStorage, fromSlot, itemData, toStorage, toSlot);
        }

        private async Task HandleEquipCommandAsync(string[] args)
        {
            if (!IsInGame) { _viewModel.AddLogMessage("Cannot equip - not in game.", LogLevel.Warning); return; }
            if (args.Length < 1 || !byte.TryParse(args[0], out byte invSlot))
            {
                _viewModel.AddLogMessage("Usage: equip <inventorySlot> [equipmentSlot]", LogLevel.Warning);
                return;
            }
            var items = _characterState.GetInventoryItems();
            if (!items.TryGetValue(invSlot, out var itemData))
            {
                _viewModel.AddLogMessage($"No item at inventory slot {invSlot}.", LogLevel.Warning);
                return;
            }
            byte? target = args.Length >= 2 && byte.TryParse(args[1], out byte explicitSlot)
                ? explicitSlot
                : GetEquipmentSlotForItem(itemData);
            if (target == null)
            {
                _viewModel.AddLogMessage($"Cannot auto-detect equipment slot for slot {invSlot}; specify it explicitly.", LogLevel.Warning);
                return;
            }
            string name = ItemDatabase.GetItemName(itemData) ?? "item";
            _viewModel.AddLogMessage($"🧥 Equipping {name} from slot {invSlot} -> equipment slot {target}.", LogLevel.Information);
            await MoveItemAsync(0, invSlot, itemData, 0, target.Value);
        }

        private async Task HandleUnequipCommandAsync(string[] args)
        {
            if (!IsInGame) { _viewModel.AddLogMessage("Cannot unequip - not in game.", LogLevel.Warning); return; }
            if (args.Length < 1 || !byte.TryParse(args[0], out byte equipSlot))
            {
                _viewModel.AddLogMessage("Usage: unequip <equipmentSlot> [inventorySlot]", LogLevel.Warning);
                return;
            }
            var items = _characterState.GetInventoryItems();
            if (!items.TryGetValue(equipSlot, out var itemData))
            {
                _viewModel.AddLogMessage($"No item equipped in slot {equipSlot}.", LogLevel.Warning);
                return;
            }
            byte? target = args.Length >= 2 && byte.TryParse(args[1], out byte explicitSlot) ? explicitSlot : FindFreeInventorySlot();
            if (target == null)
            {
                _viewModel.AddLogMessage("No free inventory slot.", LogLevel.Warning);
                return;
            }
            string name = ItemDatabase.GetItemName(itemData) ?? "item";
            _viewModel.AddLogMessage($"🧥 Unequipping {name} from slot {equipSlot} -> inventory slot {target}.", LogLevel.Information);
            await MoveItemAsync(0, equipSlot, itemData, 0, target.Value);
        }

        private async Task HandleUseCommandAsync(string[] args)
        {
            if (!IsInGame) { _viewModel.AddLogMessage("Cannot use item - not in game.", LogLevel.Warning); return; }
            if (args.Length < 1 || !byte.TryParse(args[0], out byte slot))
            {
                _viewModel.AddLogMessage("Usage: use <inventorySlot> [targetSlot]  (jewels need a target item)", LogLevel.Warning);
                return;
            }

            byte targetSlot = 0xFF;
            if (args.Length >= 2 && byte.TryParse(args[1], out byte parsedTarget))
            {
                targetSlot = parsedTarget;
            }

            await _characterService.SendConsumeItemAsync(slot, targetSlot);
            _viewModel.AddLogMessage($"🧪 Consumed slot {slot}{(targetSlot != 0xFF ? $" on slot {targetSlot}" : string.Empty)}.", LogLevel.Information);
        }

        private async Task HandleBuyCommandAsync(string[] args)
        {
            if (!IsInGame) { _viewModel.AddLogMessage("Cannot buy - not in game.", LogLevel.Warning); return; }
            if (args.Length != 1 || !byte.TryParse(args[0], out byte npcSlot))
            {
                _viewModel.AddLogMessage("Usage: buy <npcStoreSlot>", LogLevel.Warning);
                return;
            }
            await _characterService.SendBuyItemFromNpcAsync(npcSlot);
        }

        private async Task HandleSellCommandAsync(string[] args)
        {
            if (!IsInGame) { _viewModel.AddLogMessage("Cannot sell - not in game.", LogLevel.Warning); return; }
            if (args.Length != 1 || !byte.TryParse(args[0], out byte slot))
            {
                _viewModel.AddLogMessage("Usage: sell <inventorySlot>   (abre la tienda sola si hace falta)", LogLevel.Warning);
                return;
            }

            var data = _characterState.GetInventoryItems().GetValueOrDefault(slot);
            if (data == null) { _viewModel.AddLogMessage($"No item in inventory slot {slot}.", LogLevel.Warning); return; }

            if (!await OpenShopAsync()) return;

            string name = _characterState.GetItemName(data);
            _viewModel.AddLogMessage($"💰 Vendiendo {name} (slot {slot})...", LogLevel.Information);
            await _characterService.SendSellItemToNpcAsync(slot);
        }

        private async Task HandleTradeCommandAsync(string[] args)
        {
            if (!IsInGame) { _viewModel.AddLogMessage("Cannot trade - not in game.", LogLevel.Warning); return; }
            if (args.Length != 1 || !ushort.TryParse(args[0], out ushort playerId))
            {
                _viewModel.AddLogMessage("Usage: trade <playerId> (see 'monsters' for nearby ids)", LogLevel.Warning);
                return;
            }
            await _characterService.SendTradeRequestAsync(playerId);
        }

        private async Task HandleTradeAddCommandAsync(string[] args)
        {
            if (!IsInGame) { _viewModel.AddLogMessage("Cannot trade - not in game.", LogLevel.Warning); return; }
            if (args.Length != 1 || !byte.TryParse(args[0], out byte invSlot))
            {
                _viewModel.AddLogMessage("Usage: tradeadd <inventorySlot>", LogLevel.Warning);
                return;
            }
            var items = _characterState.GetInventoryItems();
            if (!items.TryGetValue(invSlot, out var itemData))
            {
                _viewModel.AddLogMessage($"No item at inventory slot {invSlot}.", LogLevel.Warning);
                return;
            }
            byte tradeSlot = 0;
            var used = _characterState.TradeItems.Keys.ToHashSet();
            while (used.Contains(tradeSlot)) tradeSlot++;
            await MoveItemAsync(0, invSlot, itemData, 1, tradeSlot);
        }

        private async Task HandleTradeRemoveCommandAsync(string[] args)
        {
            if (!IsInGame) { _viewModel.AddLogMessage("Cannot trade - not in game.", LogLevel.Warning); return; }
            if (args.Length != 1 || !byte.TryParse(args[0], out byte tradeSlot))
            {
                _viewModel.AddLogMessage("Usage: traderemove <tradeSlot>", LogLevel.Warning);
                return;
            }
            if (!_characterState.TradeItems.TryGetValue(tradeSlot, out var itemData))
            {
                _viewModel.AddLogMessage($"No item in trade slot {tradeSlot}.", LogLevel.Warning);
                return;
            }
            byte? target = FindFreeInventorySlot();
            if (target == null) { _viewModel.AddLogMessage("No free inventory slot.", LogLevel.Warning); return; }
            await MoveItemAsync(1, tradeSlot, itemData, 0, target.Value);
        }

        private void HandleTradeInfoCommand()
        {
            var sb = new System.Text.StringBuilder();
            sb.AppendLine($"Trade active: {_characterState.TradeActive}, partner: {_characterState.TradePartner ?? "-"}");
            sb.AppendLine($"  Partner money: {_characterState.TradePartnerMoney:N0} | My money: {_characterState.MyTradeMoney:N0} | My zen: {_characterState.InventoryZen:N0}");
            foreach (var kv in _characterState.TradeItems.OrderBy(k => k.Key))
            {
                sb.AppendLine($"  Trade slot {kv.Key}: {ItemDatabase.GetItemName(kv.Value) ?? "item"}");
            }
            foreach (var line in sb.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                _logger.LogInformation("TRADE {Line}", line.TrimEnd());
            }
        }

        // Helper tuning (changeable at runtime with 'set')
        private int _hpPotionPercent = 60;
        private int _mpPotionPercent = 40;
        private double _pickupRange = 3.0;
        private double _attackRange = 2.2;
        private double _chaseRange = 14.0;

        private DateTime _lastPotionAt = DateTime.MinValue;
        private DateTime _lastSoulBarrierBuffAt = DateTime.MinValue;
        private DateTime _lastExpansionBuffAt = DateTime.MinValue;
        private int _autoBuffBusy;

        /// <summary>
        /// Schedules wizard buffs without blocking the farm/attack loop. Requirements are checked
        /// client-side (level, energy, mana, AG) so after a reset the buffs are simply skipped until
        /// the character can cast them again and never hold up Evil Spirit attacks.
        /// </summary>
        private void ScheduleAutoBuffs()
        {
            if (!IsInGame) return;
            if (Interlocked.CompareExchange(ref _autoBuffBusy, 1, 0) != 0) return;

            try
            {
                ushort selfId = _characterState.Id;
                if (selfId == 0 || selfId == 0xFFFF || _characterState.CurrentHealth == 0)
                {
                    Interlocked.Exchange(ref _autoBuffBusy, 0);
                    return;
                }

                var knownSkills = _characterState.GetSkills().Select(s => s.SkillId).ToHashSet();
                var now = DateTime.UtcNow;

                // Soul Barrier (16): requires Energy 408, 70 MP, 22 AG; duration = 60s + Energy/40s.
                bool soulBarrierDue = false;
                if (knownSkills.Contains(16)
                    && _characterState.Energy >= 408
                    && _characterState.CurrentMana >= 110
                    && _characterState.CurrentAbility >= 50)
                {
                    double soulBarrierDuration = Math.Max(60.0, 60.0 + (_characterState.Energy / 40.0));
                    var soulBarrierInterval = TimeSpan.FromSeconds(Math.Max(120.0, soulBarrierDuration * 0.8));
                    soulBarrierDue = now - _lastSoulBarrierBuffAt >= soulBarrierInterval;
                }

                // Expansion of Wizardry (233): requires level 220, Energy 118, 200 MP, 50 AG; 30 min duration.
                bool expansionDue = knownSkills.Contains(233)
                    && _characterState.Level >= 220
                    && _characterState.Energy >= 118
                    && _characterState.CurrentMana >= 230
                    && _characterState.CurrentAbility >= 70
                    && now - _lastExpansionBuffAt >= TimeSpan.FromMinutes(25);

                if (!soulBarrierDue && !expansionDue)
                {
                    Interlocked.Exchange(ref _autoBuffBusy, 0);
                    return;
                }

                if (soulBarrierDue) _lastSoulBarrierBuffAt = now;
                if (expansionDue) _lastExpansionBuffAt = now;

                _ = Task.Run(async () =>
                {
                    try
                    {
                        if (soulBarrierDue)
                        {
                            await _characterService.SendTargetedSkillAsync(16, selfId);
                            _viewModel.AddLogMessage("✨ Buff renovado: Barrera del Alma (16).", LogLevel.Information);
                            await Task.Delay(200);
                        }
                        if (expansionDue && IsInGame)
                        {
                            await _characterService.SendTargetedSkillAsync(233, selfId);
                            _viewModel.AddLogMessage("✨ Buff renovado: Expansión de la Magia (233).", LogLevel.Information);
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Auto-buff failed.");
                    }
                    finally
                    {
                        Interlocked.Exchange(ref _autoBuffBusy, 0);
                    }
                });
            }
            catch
            {
                Interlocked.Exchange(ref _autoBuffBusy, 0);
                throw;
            }
        }

        /// <summary>Drinks an HP/MP potion from the inventory when the corresponding pool is low.</summary>
        private async Task TryAutoPotionAsync()
        {
            if ((DateTime.UtcNow - _lastPotionAt).TotalMilliseconds < 700) return;

            uint hp = _characterState.CurrentHealth;
            uint maxHp = Math.Max(1u, _characterState.MaximumHealth);
            if (hp * 100 / maxHp < _hpPotionPercent)
            {
                var slot = FindPotionSlot(false);
                if (slot.HasValue)
                {
                    _lastPotionAt = DateTime.UtcNow;
                    await _characterService.SendConsumeItemAsync(slot.Value);
                    return;
                }
            }

            uint mp = _characterState.CurrentMana;
            uint maxMp = Math.Max(1u, _characterState.MaximumMana);
            if (mp * 100 / maxMp < _mpPotionPercent)
            {
                var slot = FindPotionSlot(true);
                if (slot.HasValue)
                {
                    _lastPotionAt = DateTime.UtcNow;
                    await _characterService.SendConsumeItemAsync(slot.Value);
                }
            }
        }

        private async Task HandleSayCommandAsync(string[] args)
        {
            if (!IsInGame) { _viewModel.AddLogMessage("Cannot chat - not in game.", LogLevel.Warning); return; }
            if (args.Length == 0) { _viewModel.AddLogMessage("Usage: say <message>", LogLevel.Warning); return; }

            string message = string.Join(' ', args);
            await _characterService.SendPublicChatAsync(_characterState.Name, message);
        }

        private async Task HandleQuestSetCommandAsync(string[] args)
        {
            if (!IsInGame) { _viewModel.AddLogMessage("Cannot change quest state - not in game.", LogLevel.Warning); return; }
            if (args.Length != 2 || !byte.TryParse(args[0], out byte questNumber))
            {
                _viewModel.AddLogMessage("Usage: questset <questNumber> <active|complete|inactive|1|2|3>", LogLevel.Warning);
                return;
            }

            byte newState;
            switch (args[1].ToLowerInvariant())
            {
                case "active": newState = 1; break;
                case "complete": newState = 2; break;
                case "inactive": newState = 3; break;
                default:
                    if (!byte.TryParse(args[1], out newState) || newState is < 1 or > 3)
                    {
                        _viewModel.AddLogMessage("Usage: questset <questNumber> <active|complete|inactive|1|2|3>", LogLevel.Warning);
                        return;
                    }
                    break;
            }

            await _characterService.SendLegacyQuestStateSetRequestAsync(questNumber, newState);
        }

        private async Task HandleNpcActionCommandAsync(string[] args)
        {
            if (!IsInGame) { _viewModel.AddLogMessage("Cannot send NPC action - not in game.", LogLevel.Warning); return; }
            if (args.Length != 1)
            {
                _viewModel.AddLogMessage("Usage: npcaction <subcode>  (7=enter barracks, 8=enter refuge)", LogLevel.Warning);
                return;
            }

            string raw = args[0];
            byte subCode;
            bool parsed = raw.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                ? byte.TryParse(raw[2..], System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out subCode)
                : byte.TryParse(raw, out subCode);
            if (!parsed)
            {
                _viewModel.AddLogMessage("Usage: npcaction <subcode>  (7=enter barracks, 8=enter refuge)", LogLevel.Warning);
                return;
            }

            await _characterService.SendNpcActionRequestAsync(subCode);
        }

        private async Task HandleGateCommandAsync(string[] args)
        {
            if (!IsInGame) { _viewModel.AddLogMessage("Cannot enter gate - not in game.", LogLevel.Warning); return; }
            if (args.Length != 1 || !ushort.TryParse(args[0], out ushort gateNumber))
            {
                _viewModel.AddLogMessage("Usage: gate <gateNumber>", LogLevel.Warning);
                return;
            }

            await _characterService.SendEnterGateRequestAsync(gateNumber, 0, 0);
        }

        private async Task HandleWhisperCommandAsync(string[] args)
        {
            if (!IsInGame) { _viewModel.AddLogMessage("Cannot chat - not in game.", LogLevel.Warning); return; }
            if (args.Length < 2) { _viewModel.AddLogMessage("Usage: whisper <player> <message>", LogLevel.Warning); return; }

            string receiver = args[0];
            string message = string.Join(' ', args.Skip(1));
            await _characterService.SendWhisperAsync(receiver, message);
        }

        private async Task HandleSkillCommandAsync(string[] args)
        {
            if (!IsInGame) { _viewModel.AddLogMessage("Cannot cast - not in game.", LogLevel.Warning); return; }
            if (args.Length >= 1 && ushort.TryParse(args[0], out ushort skillId))
            {
                ushort targetId;
                if (args.Length == 1 || args[1].Equals("self", StringComparison.OrdinalIgnoreCase))
                {
                    targetId = _characterState.Id;
                    if (targetId == 0 || targetId == 0xFFFF)
                    {
                        _viewModel.AddLogMessage("❌ No tengo mi propio ID todavía; esperá a estar en el mundo.", LogLevel.Warning);
                        return;
                    }
                }
                else if (!ushort.TryParse(args[1], out targetId))
                {
                    _viewModel.AddLogMessage("Usage: skill <skillId> [targetId|self]", LogLevel.Warning);
                    return;
                }

                _viewModel.AddLogMessage($"✨ Casting skill {skillId} at target {targetId:X4}...", LogLevel.Information);
                await _characterService.SendTargetedSkillAsync(skillId, targetId);
            }
            else { _viewModel.AddLogMessage("Usage: skill <skillId> [targetId|self]", LogLevel.Warning); }
        }

        private async Task HandleTeleportCommandAsync(string[] args)
        {
            if (!IsInGame) { _viewModel.AddLogMessage("Cannot teleport - not in game.", LogLevel.Warning); return; }
            if (args.Length != 2 || !byte.TryParse(args[0], out byte x) || !byte.TryParse(args[1], out byte y))
            {
                _viewModel.AddLogMessage("Usage: teleport <x> <y> (skill 6, alcance 6, celda caminable)", LogLevel.Warning);
                return;
            }

            _viewModel.AddLogMessage($"🌀 Teleport (skill 6) a ({x},{y})...", LogLevel.Information);
            await _characterService.SendEnterGateRequestAsync(0, x, y);
        }

        private async Task HandleGuildLeaveCommandAsync(string[] args)
        {
            if (!IsInGame) { _viewModel.AddLogMessage("Cannot leave guild - not in game.", LogLevel.Warning); return; }
            string characterName = _characterState.Name;
            if (string.IsNullOrWhiteSpace(characterName))
            {
                _viewModel.AddLogMessage("❌ No character name yet.", LogLevel.Warning);
                return;
            }

            // The server checks the account security code. With no code configured, older OpenMU
            // builds compare against "" and never accept the password; use "empty" to send "".
            string code;
            if (args.Length >= 1 && args[0].Equals("empty", StringComparison.OrdinalIgnoreCase))
            {
                code = string.Empty;
            }
            else if (args.Length >= 1)
            {
                code = string.Join(' ', args);
            }
            else
            {
                code = _settings.Password;
            }
            if (string.IsNullOrEmpty(code) && args.Length == 0)
            {
                _viewModel.AddLogMessage("❌ No hay código/password configurado. Usá: guildleave <código>", LogLevel.Warning);
                return;
            }

            _viewModel.AddLogMessage($"🛡️ Solicitando salir del guild como {characterName}...", LogLevel.Information);
            await _characterService.SendGuildKickPlayerRequestAsync(characterName, code);
        }

        private async Task HandleGuildKickCommandAsync(string[] args)
        {
            if (!IsInGame) { _viewModel.AddLogMessage("Cannot kick guild member - not in game.", LogLevel.Warning); return; }
            if (args.Length < 1)
            {
                _viewModel.AddLogMessage("Usage: guildkick <playerName> [código]", LogLevel.Warning);
                return;
            }

            string playerName = args[0];
            string code = args.Length >= 2 ? string.Join(' ', args.Skip(1)) : _settings.Password;
            if (string.IsNullOrEmpty(code))
            {
                _viewModel.AddLogMessage("❌ No hay código/password configurado.", LogLevel.Warning);
                return;
            }

            _viewModel.AddLogMessage($"🛡️ Solicitando kick de {playerName} del guild...", LogLevel.Information);
            await _characterService.SendGuildKickPlayerRequestAsync(playerName, code);
        }

        private async Task HandlePartyAcceptCommandAsync(string[] args)
        {
            if (!IsInGame) { _viewModel.AddLogMessage("Cannot accept party - not in game.", LogLevel.Warning); return; }
            ushort requesterId = 0;
            if (args.Length >= 1 && !ushort.TryParse(args[0], out requesterId))
            {
                _viewModel.AddLogMessage("Usage: partyaccept [requesterId]", LogLevel.Warning);
                return;
            }
            _viewModel.AddLogMessage($"👥 Aceptando invitación de party (requester {requesterId})...", LogLevel.Information);
            await _characterService.SendPartyInviteResponseAsync(true, requesterId);
        }

        private async Task HandleNovaCommandAsync(string[] args)
        {
            if (!IsInGame) { _viewModel.AddLogMessage("Cannot cast Nova - not in game.", LogLevel.Warning); return; }
            ushort selfId = _characterState.Id;
            if (selfId == 0 || selfId == 0xFFFF)
            {
                _viewModel.AddLogMessage("❌ No tengo mi propio ID todavía; esperá a estar en el mundo.", LogLevel.Warning);
                return;
            }

            int holdMs = 1500;
            if (args.Length >= 1 && int.TryParse(args[0], out int parsedMs))
            {
                holdMs = Math.Clamp(parsedMs, 0, 6500);
            }
            else if (args.Length >= 1 && !args[0].Equals("auto", StringComparison.OrdinalIgnoreCase))
            {
                _viewModel.AddLogMessage("Usage: nova [holdMs] [targetId]", LogLevel.Warning);
                return;
            }

            ushort targetId = selfId;
            if (args.Length >= 2 && ushort.TryParse(args[1], out ushort explicitTarget))
            {
                targetId = explicitTarget;
            }
            else
            {
                var nearest = FindNearestMonster(8.0);
                if (nearest != null) targetId = nearest.Id;
            }

            _viewModel.AddLogMessage($"☄️ Nova: inicio (skill 58), carga {holdMs} ms, liberación (skill 40) sobre {targetId:X4}...", LogLevel.Information);
            await _characterService.SendTargetedSkillAsync(58, selfId);
            await Task.Delay(holdMs);
            await _characterService.SendTargetedSkillAsync(40, targetId);
        }

        private async Task HandleSkillNearCommandAsync(string[] args)
        {
            if (!IsInGame) { _viewModel.AddLogMessage("Cannot cast - not in game.", LogLevel.Warning); return; }
            if (args.Length != 1 || !ushort.TryParse(args[0], out ushort skillId))
            {
                _viewModel.AddLogMessage("Usage: skillnear <skillId>", LogLevel.Warning);
                return;
            }
            var target = FindNearestNpc(3);
            if (target == null) { _viewModel.AddLogMessage("No target in range.", LogLevel.Information); return; }
            _viewModel.AddLogMessage($"✨ Casting skill {skillId} at nearest '{target.Name}' {target.Id:X4} ({target.PositionX},{target.PositionY})...", LogLevel.Information);
            await _characterService.SendTargetedSkillAsync(skillId, target.Id);
        }

        private NpcScopeObject? FindNearestNpc(double maxDistance)
        {
            return _scopeManager.GetScopeItems(ScopeObjectType.Npc)
                .OfType<NpcScopeObject>()
                .Where(n => n.PositionX != 0 || n.PositionY != 0)
                .Select(n => new
                {
                    Obj = n,
                    Distance = Math.Sqrt(Math.Pow(n.PositionX - (int)_characterState.PositionX, 2) + Math.Pow(n.PositionY - (int)_characterState.PositionY, 2))
                })
                .Where(x => x.Distance <= maxDistance)
                .OrderBy(x => x.Distance)
                .Select(x => x.Obj)
                .FirstOrDefault();
        }

        // Lorencia hunting monster types (0..14); town NPCs use higher type numbers.
        private NpcScopeObject? FindNearestMonster(double maxDistance)
        {
            return _scopeManager.GetScopeItems(ScopeObjectType.Npc)
                .OfType<NpcScopeObject>()
                .Where(n => !NpcDatabase.IsNpc(n.TypeNumber))
                .Where(n => n.PositionX != 0 || n.PositionY != 0)
                .Select(n => new
                {
                    Obj = n,
                    Distance = Math.Sqrt(Math.Pow(n.PositionX - (int)_characterState.PositionX, 2) + Math.Pow(n.PositionY - (int)_characterState.PositionY, 2))
                })
                .Where(x => x.Distance <= maxDistance)
                .OrderBy(x => x.Distance)
                .Select(x => x.Obj)
                .FirstOrDefault();
        }

        private byte GetDirectionToward(byte targetX, byte targetY)
        {
            int dx = Math.Sign(targetX - _characterState.PositionX);
            int dy = Math.Sign(targetY - _characterState.PositionY);
            if (dx == 0 && dy == 0) return 0;

            for (byte d = 0; d < DirectionOffsets.Length; d++)
            {
                if (DirectionOffsets[d] == (dx, dy)) return d;
            }

            return 0;
        }

        private void StartFarm()
        {
            _cancelMovement = false;
            if (_farmCts != null)
            {
                _viewModel.AddLogMessage("🌾 Farm is already running.", LogLevel.Warning);
                return;
            }

            _farmCts = new CancellationTokenSource();
            var token = _farmCts.Token;
            _ = Task.Run(async () =>
            {
                _logger.LogInformation("🌾 Farm loop started.");
                var roamDirections = new byte[] { 4, 3, 2, 1, 0, 7, 6, 5 };
                int roamIndex = Random.Shared.Next(roamDirections.Length);
                while (!token.IsCancellationRequested)
                {
                    try
                    {
                        if (!IsInGame)
                        {
                            await Task.Delay(1000, token);
                            continue;
                        }

                        if (_isWalking)
                        {
                            await Task.Delay(300, token);
                            continue;
                        }

                        if (_viewModel.HelperPotion)
                        {
                            await TryAutoPotionAsync();
                        }

                        ScheduleAutoBuffs();

                        uint hp = _characterState.CurrentHealth;
                        uint maxHp = Math.Max(1u, _characterState.MaximumHealth);
                        if (hp * 100 / maxHp < 25 && FindPotionSlot(false) == null)
                        {
                            _logger.LogWarning("🌾 Farm paused: low HP {Hp}/{Max} and no potions.", hp, maxHp);
                            _viewModel.AddLogMessage("🌾 Farm paused: low HP and no potions.", LogLevel.Warning);
                            break;
                        }

                        // Attack first: picking up must never starve combat while monsters are in range.
                        var target = _viewModel.HelperAttack
                            ? FindNearestMonster(SelectedSkillId > 0 ? Math.Max(_attackRange, 3.0) : _attackRange)
                            : null;
                        if (target != null)
                        {
                            await AttackTargetAsync(target);
                            try { await Task.Delay(700, token); } catch (OperationCanceledException) { break; }
                            continue;
                        }

                        if (_viewModel.HelperPickup && await TryPickupNearbyAsync(_pickupRange))
                        {
                            try { await Task.Delay(200, token); } catch (OperationCanceledException) { break; }
                            continue;
                        }

                        var far = FindNearestMonster(_chaseRange);
                        if (far != null)
                        {
                            await WalkNearAsync(far.PositionX, far.PositionY, SelectedSkillId > 0 ? 2.5 : 1.8);
                        }
                        else if (_viewModel.HelperRoam)
                        {
                            // Nothing in scope: roam to a random nearby walkable tile (paced A* walking).
                            var terrain = GetTerrain();
                            if (terrain != null)
                            {
                                var (dx, dy) = DirectionOffsets[roamDirections[roamIndex % roamDirections.Length]];
                                int nx = _characterState.PositionX + (dx * 5);
                                int ny = _characterState.PositionY + (dy * 5);
                                roamIndex++;

                                if (!terrain.IsWalkable(nx, ny))
                                {
                                    nx = _characterState.PositionX + dx;
                                    ny = _characterState.PositionY + dy;
                                }

                                if (terrain.IsWalkable(nx, ny))
                                {
                                    await WalkPathAsync((byte)nx, (byte)ny);
                                }
                            }
                        }
                    }
                    catch (OperationCanceledException) { break; }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "💥 Farm loop error.");
                    }

                    try { await Task.Delay(800, token); } catch (OperationCanceledException) { break; }
                }

                _logger.LogInformation("🌾 Farm loop stopped.");
            }, token);
        }

        private void StopFarm()
        {
            if (_farmCts == null)
            {
                _viewModel.AddLogMessage("🌾 Farm is not running.", LogLevel.Information);
                return;
            }

            _farmCts.Cancel();
            _farmCts.Dispose();
            _farmCts = null;
            _logger.LogInformation("🌾 Farm stop requested.");
        }

        // --- Follow mode (get carried by a stronger player) ---

        private CancellationTokenSource? _followCts;
        private string? _followTargetName;

        private PlayerScopeObject? FindPlayer(string target)
        {
            var players = _scopeManager.GetScopeItems(ScopeObjectType.Player).OfType<PlayerScopeObject>().ToList();
            if (ushort.TryParse(target, out ushort id))
            {
                return players.FirstOrDefault(p => p.Id == id || p.RawId == id);
            }
            return players.FirstOrDefault(p => string.Equals(p.Name, target, StringComparison.OrdinalIgnoreCase));
        }

        private void ListNearbyPlayers()
        {
            if (!IsInGame) { _viewModel.AddLogMessage("Cannot list players - not in game.", LogLevel.Warning); return; }
            var players = _scopeManager.GetScopeItems(ScopeObjectType.Player)
                .OfType<PlayerScopeObject>()
                .Where(p => !string.Equals(p.Name, _characterState.Name, StringComparison.OrdinalIgnoreCase))
                .Select(p => new
                {
                    Player = p,
                    Distance = Math.Sqrt(Math.Pow(p.PositionX - (int)_characterState.PositionX, 2) + Math.Pow(p.PositionY - (int)_characterState.PositionY, 2))
                })
                .OrderBy(p => p.Distance)
                .ToList();

            if (players.Count == 0) { _viewModel.AddLogMessage("No other players in scope.", LogLevel.Information); return; }
            foreach (var p in players)
            {
                _logger.LogInformation("PLAYER id={Id} dec={Dec} name='{Name}' x={X} y={Y} d={D:0.0}",
                    p.Player.Id, p.Player.Id, p.Player.Name, p.Player.PositionX, p.Player.PositionY, p.Distance);
            }
        }

        private void StartFollow(string target)
        {
            _cancelMovement = false;
            if (!IsInGame) { _viewModel.AddLogMessage("Cannot follow - not in game.", LogLevel.Warning); return; }
            if (_followCts != null) StopFollow();
            if (_farmCts != null) StopFarm();

            _followTargetName = target;
            _followCts = new CancellationTokenSource();
            var token = _followCts.Token;
            _ = Task.Run(async () =>
            {
                _logger.LogInformation("🚶 Follow started: target {Target}.", target);
                _viewModel.AddLogMessage($"🚶 Following {target}.", LogLevel.Information);
                while (!token.IsCancellationRequested)
                {
                    try
                    {
                        if (!IsInGame) { await Task.Delay(1000, token); continue; }
                        if (_isWalking) { await Task.Delay(300, token); continue; }

                        if (_viewModel.HelperPotion)
                        {
                            await TryAutoPotionAsync();
                        }

                        var targetPlayer = FindPlayer(_followTargetName!);
                        if (targetPlayer == null)
                        {
                            await Task.Delay(1200, token);
                            continue;
                        }

                        double distance = Math.Sqrt(
                            Math.Pow(targetPlayer.PositionX - (int)_characterState.PositionX, 2) +
                            Math.Pow(targetPlayer.PositionY - (int)_characterState.PositionY, 2));

                        if (distance > 3.0)
                        {
                            await WalkPathAsync(targetPlayer.PositionX, targetPlayer.PositionY);
                        }
                        else if (_viewModel.HelperPickup && await TryPickupNearbyAsync(_pickupRange + 1.0))
                        {
                            await Task.Delay(400, token);
                        }
                    }
                    catch (OperationCanceledException) { break; }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "🚶 Follow loop error.");
                    }

                    try { await Task.Delay(500, token); } catch (OperationCanceledException) { break; }
                }
                _logger.LogInformation("🚶 Follow loop stopped.");
            }, token);
        }

        private void StopFollow()
        {
            if (_followCts == null)
            {
                _viewModel.AddLogMessage("🚶 Follow is not running.", LogLevel.Information);
                return;
            }
            _followCts.Cancel();
            _followCts.Dispose();
            _followCts = null;
            _followTargetName = null;
            _logger.LogInformation("🚶 Follow stop requested.");
            _viewModel.AddLogMessage("🚶 Follow stopped.", LogLevel.Information);
        }

        private byte GetDirectionToTarget(ushort targetId)
        {
            var target = _scopeManager.GetScopeItems(ScopeObjectType.Npc)
                .FirstOrDefault(o => o.Id == targetId || o.RawId == targetId);
            if (target == null) return 0;
            int dx = target.PositionX - _characterState.PositionX;
            int dy = target.PositionY - _characterState.PositionY;
            if (dx == 0 && dy == 0) return 0;
            double angle = Math.Atan2(dy, dx) * 180.0 / Math.PI; // 0 = East, 90 = North
            int sector = (int)Math.Round(angle / 45.0);
            sector %= 8; if (sector < 0) sector += 8;
            // standard MU: 0=W, 1=SW, 2=S, 3=SE, 4=E, 5=NE, 6=N, 7=NW
            return (byte)((sector + 4) % 8);
        }

        // --- Metody pomocnicze (prywatne) ---
        public void SignalMovementHandled()
        {
            if (_isWalking)
            {
                _logger.LogDebug("🚶 Movement processed, unlocking walk command.");
                _isWalking = false;
            }
        }

        public void SignalMovementHandledIfWalking()
        {
            if (_isWalking)
            {
                _logger.LogWarning("🚶 Releasing walk lock due to error or unexpected state.");
                _isWalking = false;
            }
        }

        private async Task StartWalkSequenceAsync(byte[] path, byte? targetX = null, byte? targetY = null)
        {
            var translatedPath = path.Select(TranslateDirection).ToArray();
            if (translatedPath.Length == 0) return;
            _isWalking = true;
            _ = Task.Run(async () =>
            {
                await Task.Delay(4500);
                if (_isWalking)
                {
                    _logger.LogWarning("🚶 Walk lock watchdog released a stuck walk state.");
                    _isWalking = false;
                }
            });
            try
            {
                byte firstTranslatedStep = translatedPath[0];
                byte animationNumber = 1;
                _viewModel.AddLogMessage($"🚶 Sending walk sequence ({translatedPath.Length} steps)...", LogLevel.Debug);
                await _characterService.SendAnimationRequestAsync(firstTranslatedStep, animationNumber);
                await _characterService.SendWalkRequestAsync(_characterState.PositionX, _characterState.PositionY, translatedPath);
            }
            catch (Exception ex)
            {
                _viewModel.AddLogMessage($"Error during walk sequence: {ex.Message}", LogLevel.Error);
                _isWalking = false;
            }
        }

        private byte TranslateDirection(byte standardDirection)
        {
            if (_serverDirectionMap.TryGetValue(standardDirection, out byte serverDirection))
            {
                return serverDirection;
            }
            _logger.LogWarning("No translation found for direction {StandardDir}, using original.", standardDirection);
            return standardDirection;
        }

        private byte[] GenerateSimplePathTowards(byte startX, byte startY, byte targetX, byte targetY)
        {
            const int MaxStepsPerPacket = 15;
            var path = new List<byte>(MaxStepsPerPacket);
            int currentX = startX; int currentY = startY;

            for (int i = 0; i < MaxStepsPerPacket; i++)
            {
                int dx = targetX - currentX; int dy = targetY - currentY;
                if (dx == 0 && dy == 0) break;
                byte bestDirection = 0xFF;

                if (dx == 0) bestDirection = dy > 0 ? (byte)2 : (byte)6; // S lub N
                else if (dy == 0) bestDirection = dx > 0 ? (byte)4 : (byte)0; // E lub W
                else if (dx > 0 && dy > 0) bestDirection = 3; // SE
                else if (dx < 0 && dy > 0) bestDirection = 1; // SW
                else if (dx > 0 && dy < 0) bestDirection = 5; // NE
                else if (dx < 0 && dy < 0) bestDirection = 7; // NW

                if (bestDirection <= 7)
                {
                    path.Add(bestDirection);
                    switch (bestDirection) { case 0: currentX--; break; case 1: currentX--; currentY++; break; case 2: currentY++; break; case 3: currentX++; currentY++; break; case 4: currentX++; break; case 5: currentX++; currentY--; break; case 6: currentY--; break; case 7: currentX--; currentY--; break; }
                }
                else { _viewModel.AddLogMessage($"Pathfinding failed from ({currentX},{currentY}) to ({targetX},{targetY})", LogLevel.Warning); break; }
            }
            return path.ToArray();
        }

        private async Task AttemptPickupWithRetryAsync(ushort targetItemIdRaw)
        {
            int attempts = 0; const int maxAttempts = 3; bool pickupSuccess = false;
            DateTime startTime = DateTime.UtcNow; const int retryDelayMs = 200; const int timeoutSeconds = 5;

            while (!pickupSuccess && attempts < maxAttempts && (DateTime.UtcNow - startTime).TotalSeconds < timeoutSeconds)
            {
                PickupHandled = false; LastPickupSucceeded = false;
                await SendPickupRequestAsync(targetItemIdRaw);
                await Task.Delay(retryDelayMs);

                if (PickupHandled) { pickupSuccess = LastPickupSucceeded; break; }
                else { _viewModel.AddLogMessage($"Pickup attempt {attempts + 1}: No response yet...", LogLevel.Debug); }

                attempts++;
            }

            if (!PickupHandled) { _viewModel.AddLogMessage("Pickup attempt timed out or failed without response.", LogLevel.Warning); }
            else if (pickupSuccess) { _viewModel.AddLogMessage("✅ Pickup successful confirmed.", LogLevel.Information); }
            else { _viewModel.AddLogMessage("❌ Pickup failed or item stacked.", LogLevel.Warning); }
        }

        private async Task SendPickupRequestAsync(ushort targetItemIdRaw)
        {
            ushort itemIdMasked = (ushort)(targetItemIdRaw & 0x7FFF);
            try
            {
                if (_packetRouter.TargetVersion == TargetProtocolVersion.Version075)
                {
                    await _connectionManager.Connection.SendPickupItemRequest075Async(itemIdMasked);
                }
                else
                {
                    await _connectionManager.Connection.SendPickupItemRequestAsync(itemIdMasked);
                }
                _viewModel.AddLogMessage($"✔️ Pickup request sent for RAW ID {targetItemIdRaw:X4}.", LogLevel.Information);
            }
            catch (Exception ex)
            {
                _viewModel.AddLogMessage($"💥 Error sending pickup packet for Masked ID {itemIdMasked:X4}: {ex.Message}", LogLevel.Error);
            }
        }

        /// <summary>
        /// Seeds the static town NPC positions, so the client can walk to a merchant/vault keeper
        /// even before it has been seen in the current scope.
        /// </summary>
        private void SeedKnownNpcPositions()
        {
            if (_characterState.MapId == 0) // Lorencia
            {
                _scopeManager.RememberNpcPosition(255, 123, 135); // Lumen the Barmaid (merchant)
                _scopeManager.RememberNpcPosition(254, 118, 113); // Pasi the Mage (merchant)
                _scopeManager.RememberNpcPosition(240, 146, 110); // Safety Guardian (vault keeper)
                _scopeManager.RememberNpcPosition(371, 130, 126); // Leo the Helper
            }
            else if (_characterState.MapId == 51) // Elbeland (Elveland)
            {
                _scopeManager.RememberNpcPosition(256, 37, 241); // Lahap (jewel mixing)
            }
        }

        public void SetInGameStatus(bool inGame)
        {
            bool changed = _characterState.IsInGame != inGame;
            _characterState.IsInGame = inGame;

            if (changed)
            {
                if (inGame)
                {
                    SeedKnownNpcPositions();
                    _currentState = ClientConnectionState.InGame;
                    _viewModel.AddLogMessage("🟢 Character is now in-game. Enter commands in the input box.", LogLevel.Information);
                }
                else
                {
                    if (_connectionManager.IsConnected)
                    {
                        _currentState = ClientConnectionState.ConnectedToGameServer;
                        _viewModel.AddLogMessage("🚪 Character left the game world (still connected). Select a character.", LogLevel.Information);
                    }
                    else
                    {
                        _currentState = ClientConnectionState.Disconnected;
                        _viewModel.AddLogMessage("🚪 Character left the game world (disconnected).", LogLevel.Information);
                    }
                }
                _viewModel.UpdateConnectionState(_currentState);
                _viewModel.UpdateCharacterStateDisplay();
            }
        }

        private ValueTask HandlePacketAsync(ReadOnlySequence<byte> sequence)
        {
            _lastPacketAt = DateTime.UtcNow;
            return new ValueTask(_packetRouter.RoutePacketAsync(sequence));
        }

        private async ValueTask HandleDisconnectAsync()
        {
            // A disconnect can be reported by both the old connection and the packet router (and by the
            // watchdog); handle it once so we don't spawn competing reconnect loops/sessions.
            if (Interlocked.Exchange(ref _disconnectHandling, 1) != 0) return;
            try
            {
                _currentState = ClientConnectionState.Disconnected;
                _viewModel.UpdateConnectionState(_currentState);
                _viewModel.AddLogMessage("🔌 Connection lost.", LogLevel.Warning);
                SetInGameStatus(false);
                await _packetRouter.OnDisconnected();
                ScheduleReconnect();
            }
            finally
            {
                Interlocked.Exchange(ref _disconnectHandling, 0);
            }
        }

        /// <summary>
        /// Starts the auto-reconnect loop (no-op if it is already running or disabled).
        /// </summary>
        private void ScheduleReconnect()
        {
            if (!_autoReconnect || _disposing) return;
            if (Interlocked.CompareExchange(ref _reconnectRunning, 1, 0) != 0) return;
            _ = Task.Run(ReconnectLoopAsync);
        }

        /// <summary>
        /// Reconnects to the Connect Server, selects the server, logs in and re-selects the last
        /// character, then resumes farming. Retries with backoff until it succeeds or auto-reconnect
        /// is disabled.
        /// </summary>
        private async Task ReconnectLoopAsync()
        {
            int attempt = 0;
            try
            {
                while (_autoReconnect && !_disposing)
                {
                    attempt++;
                    int delayMs = Math.Min(30000, 3000 * attempt);
                    _viewModel.AddLogMessage($"♻️ Reconnect attempt #{attempt} in {delayMs / 1000}s...", LogLevel.Information);
                    await Task.Delay(delayMs);
                    if (!_autoReconnect || _disposing) break;

                    try
                    {
                        // A cancelled token from a previous failure would stop the new receive loop.
                        try { _cancellationTokenSource?.Dispose(); } catch { /* ignore */ }
                        _cancellationTokenSource = new CancellationTokenSource();

                        if (_connectionManager.IsConnected)
                        {
                            await _connectionManager.DisconnectAsync();
                        }

                        await ConnectToConnectServerAsync();
                        if (_currentState != ClientConnectionState.ConnectedToConnectServer)
                        {
                            _viewModel.AddLogMessage("♻️ Connect Server not reachable yet; will retry.", LogLevel.Warning);
                            continue;
                        }

                        await RequestServerList();
                        // The UI auto-connect flow can immediately advance the state past
                        // ReceivedServerList. Wait for a state at least that far instead of
                        // polling for the transient state exactly, otherwise the loop thinks the
                        // server list never arrived and later disconnects a healthy session.
                        if (!await WaitUntilAsync(() => IsStateAtLeast(ClientConnectionState.ReceivedServerList), 15000))
                        {
                            _viewModel.AddLogMessage("♻️ No server list received; retrying.", LogLevel.Warning);
                            continue;
                        }

                        if (_currentState == ClientConnectionState.ReceivedServerList)
                        {
                            ushort serverId = _serverList.FirstOrDefault()?.ServerId ?? 0;
                            await HandleServerSelectionAsync(serverId);
                        }

                        if (!await WaitUntilAsync(() => IsStateAtLeast(ClientConnectionState.ConnectedToGameServer), 30000))
                        {
                            _viewModel.AddLogMessage("♻️ Could not reach the Game Server; retrying.", LogLevel.Warning);
                            continue;
                        }

                        // GameServerEntered (F1 00) triggers the login automatically, and the
                        // character list handler starts the auto-select flow. Wait for either path.
                        if (!await WaitUntilAsync(() => _pendingCharacterSelection is { Count: > 0 }
                                                 || _currentState == ClientConnectionState.SelectingCharacter
                                                 || _characterState.IsInGame, 25000))
                        {
                            _viewModel.AddLogMessage("♻️ Character list not received; retrying.", LogLevel.Warning);
                            continue;
                        }

                        if (_currentState == ClientConnectionState.ConnectedToGameServer && _pendingCharacterSelection is { Count: > 0 })
                        {
                            // Give the UI auto-select a moment first, to avoid sending two competing
                            // SelectCharacter requests for the same session.
                            await Task.Delay(500);
                            if (_currentState == ClientConnectionState.ConnectedToGameServer && _pendingCharacterSelection is { Count: > 0 })
                            {
                                string pendingName = _lastCharacterName ?? _pendingCharacterSelection[0].Name;
                                await HandleSelectCharacterCommandAsync(pendingName);
                            }
                        }

                        if (!await WaitUntilAsync(() => _characterState.IsInGame, 25000))
                        {
                            _viewModel.AddLogMessage("♻️ Character did not enter the world; retrying.", LogLevel.Warning);
                            continue;
                        }

                        string characterName = _lastCharacterName ?? _characterState.Name ?? "?";

                        _viewModel.AddLogMessage($"♻️ Reconnected as {characterName}.", LogLevel.Information);
                        if (_followTargetName != null && _followCts == null)
                        {
                            StartFollow(_followTargetName);
                        }
                        else if (_farmCts == null)
                        {
                            StartFarm();
                        }
                        break;
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "♻️ Reconnect attempt failed.");
                        _viewModel.AddLogMessage($"♻️ Reconnect error: {ex.Message}", LogLevel.Warning);
                    }
                }
            }
            finally
            {
                Interlocked.Exchange(ref _reconnectRunning, 0);
            }
        }

        private bool IsStateAtLeast(ClientConnectionState target)
        {
            var state = _currentState;
            return state != ClientConnectionState.Disconnected && state >= target;
        }

        private static async Task<bool> WaitUntilAsync(Func<bool> condition, int timeoutMs)
        {
            var started = DateTime.UtcNow;
            while ((DateTime.UtcNow - started).TotalMilliseconds < timeoutMs)
            {
                if (condition()) return true;
                await Task.Delay(250);
            }
            return condition();
        }

        /// <summary>
        /// Detects a dead-but-open connection while farming and forces a reconnect.
        /// </summary>
        private async Task WatchdogLoopAsync()
        {
            while (!_disposing)
            {
                await Task.Delay(15000);
                if (_disposing) break;
                if (_farmCts == null || !_characterState.IsInGame) continue;
                var silence = DateTime.UtcNow - _lastPacketAt;
                if (silence.TotalSeconds > 120)
                {
                    _viewModel.AddLogMessage($"⏱️ No packets for {(int)silence.TotalSeconds}s while farming; forcing reconnect.", LogLevel.Warning);
                    _lastPacketAt = DateTime.UtcNow;
                    try { await _connectionManager.DisconnectAsync(); } catch { /* ignore */ }
                    await HandleDisconnectAsync();
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            _viewModel.AddLogMessage("🧹 Disposing client resources...", LogLevel.Information);
            _cancellationTokenSource?.Cancel();
            await _connectionManager.DisposeAsync();
            _cancellationTokenSource?.Dispose();
            _viewModel.AddLogMessage("🛑 Client stopped.", LogLevel.Information);
            GC.SuppressFinalize(this);
        }

        internal void UpdateConsoleTitle()
        {
            return;
        }

        /// <summary>
        /// Watches /tmp/mucc_cmd for command lines and executes them.
        /// This allows deterministic, script-driven control without GUI interaction.
        /// </summary>
        private void StartFileCommandWatcher()
        {
            _ = Task.Run(async () =>
            {
                while (true)
                {
                    try
                    {
                        foreach (var commandFilePath in new[] { "/tmp/mucc_cmd", "/tmp/mucc_auto_cmd" })
                        {
                            try
                            {
                                if (!File.Exists(commandFilePath)) continue;
                                string content = (await File.ReadAllTextAsync(commandFilePath)).Trim();
                                try { File.Delete(commandFilePath); } catch { }
                                foreach (var rawLine in content.Split('\n', StringSplitOptions.RemoveEmptyEntries))
                                {
                                    string line = rawLine.Trim();
                                    if (line.Length == 0) continue;
                                    _logger.LogInformation("📥 File command ({File}): {Command}", commandFilePath, line);
                                    _ = Task.Run(() => ProcessCommandAsync(line));
                                }
                            }
                            catch (Exception ex)
                            {
                                _logger.LogError(ex, "💥 File command watcher error for {File}.", commandFilePath);
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "💥 File command watcher error.");
                    }

                    await Task.Delay(200);
                }
            });
        }
    }
}