using Microsoft.Extensions.Logging;
using MUnique.OpenMU.Network.Packets;
using MUnique.OpenMU.Network.Packets.ServerToClient;
using MuOnlineConsole.Client; // For SimpleLoginClient
using MuOnlineConsole.Core.Utilities; // For PacketHandlerAttribute
using MuOnlineConsole.Networking.Services; // For CharacterService

namespace MuOnlineConsole.Networking.PacketHandling.Handlers
{
    /// <summary>
    /// Handles miscellaneous game server packets that don't fit into other categories.
    /// </summary>
    public class MiscGamePacketHandler : IGamePacketHandler
    {
        private readonly ILogger<MiscGamePacketHandler> _logger;
        private readonly SimpleLoginClient _client; // Needed for state transitions etc.
        private readonly CharacterService _characterService; // Needed for char list request
        private readonly TargetProtocolVersion _targetVersion; // Store the version locally
        private readonly CharacterState _characterState; // Needed for store/inventory state

        public MiscGamePacketHandler(ILoggerFactory loggerFactory, SimpleLoginClient client, CharacterService characterService, TargetProtocolVersion targetVersion, CharacterState characterState)
        {
            _logger = loggerFactory.CreateLogger<MiscGamePacketHandler>();
            _client = client;
            _characterService = characterService;
            _targetVersion = targetVersion; // Store it
            _characterState = characterState;
        }

        [PacketHandler(0xF9, 0x01)] // OpenNpcDialog (quest / buff dialogs)
        public Task HandleOpenNpcDialogAsync(Memory<byte> packet)
        {
            try
            {
                _logger.LogInformation("📜 NPC dialog opened: {Data}", Convert.ToHexString(packet.Span));
                _client.ViewModel.AddLogMessage("📜 NPC dialog opened (quest/buff).", LogLevel.Information);
                _client.ViewModel.OpenNpcDialog(_characterState.NpcWindowName ?? "NPC", "Diálogo del NPC",
                    "Este NPC abrió un diálogo. Elegí una opción en el juego o cerrá esta ventana.",
                    showSell: false, showBuy: false);
            }
            catch (Exception ex) { _logger.LogError(ex, "💥 Error parsing OpenNpcDialog."); }
            return Task.CompletedTask;
        }

        [PacketHandler(0x30, PacketRouter.NoSubCode)] // NpcWindowResponse
        public Task HandleNpcWindowAsync(Memory<byte> packet)
        {
            try
            {
                if (packet.Length >= 4)
                {
                    byte window = packet.Span[3];
                    _characterState.StoreOpen = true;
                    _characterState.NpcWindowType = window;
                    _logger.LogInformation("🗨️ NPC window opened: {Window} ({Data})", window, Convert.ToHexString(packet.Span));
                    _client.ViewModel.AddLogMessage($"🗨️ Ventana NPC abierta: tipo {window}.", LogLevel.Debug);

                    string npcName = _characterState.NpcWindowName ?? "NPC";
                    string kind = window switch
                    {
                        0 or 1 => "Tienda",
                        2 => "Vault (baúl)",
                        3 => "Chaos Machine",
                        9 => "Lahap (joyas)",
                        37 => "Market Union",
                        _ => $"Ventana {window}",
                    };
                    string hint = window switch
                    {
                        0 or 1 => "Elegí un item para comprar o vendé el junk desde acá.",
                        2 => "Guardá/retirá items desde el inventario (click derecho).",
                        3 => "Poné los items en la máquina y usá 'chaos <tipo> confirm'.",
                        9 => "Necesitás 10 joyas del mismo tipo.",
                        37 => "Mercado entre jugadores.",
                        _ => string.Empty,
                    };
                    // Only merchant windows trade: a vault stores, a chaos machine crafts, etc.
                    bool isShop = window is 0 or 1;
                    _client.ViewModel.OpenNpcDialog(npcName, kind, hint, showSell: isShop, showBuy: isShop, isVault: window == 2);

                    var options = new List<(string Label, string Command)>();
                    if (window is 0 or 1)
                    {
                        options.Add(("Vender junk (confirmar)", "selljunk confirm"));
                    }
                    else if (window == 2)
                    {
                        options.Add(("Ver contenido del vault", "vault"));
                    }
                    else if (window == 9)
                    {
                        options.Add(("Mezclar Bless x10", "jewelmix bless 10"));
                        options.Add(("Mezclar Soul x10", "jewelmix soul 10"));
                    }
                    _client.ViewModel.SetNpcOptions(options);
                }
            }
            catch (Exception ex) { _logger.LogError(ex, "💥 Error parsing NpcWindowResponse."); }
            return Task.CompletedTask;
        }

        [PacketHandler(0x31, PacketRouter.NoSubCode)] // StoreItemList
        public Task HandleStoreItemListAsync(Memory<byte> packet)
        {
            try
            {
                if (packet.Length < 6) return Task.CompletedTask;
                byte window = packet.Span[4];
                byte count = packet.Span[5];
                const int itemSize = 13; // 1 byte slot + 12 bytes item data (Season 6)

                // The same packet is used for merchant shops and for the vault: when the open NPC
                // window is the vault (2), the list contains the warehouse items.
                bool isVault = _characterState.NpcWindowType == 2;
                if (isVault)
                {
                    _characterState.ClearVault();
                }
                else
                {
                    _characterState.ClearStore();
                    _characterState.StoreWindowType = window;
                    _characterState.StoreOpen = true;
                }

                _logger.LogInformation("{Kind} list: window={Window}, items={Count}", isVault ? "🏦 Vault" : "🛒 Store", window, count);

                int offset = 6;
                for (int i = 0; i < count && offset + itemSize <= packet.Length; i++)
                {
                    byte slot = packet.Span[offset];
                    var itemData = packet.Slice(offset + 1, 12).ToArray();
                    string name = ItemDatabase.GetItemName(itemData) ?? "Unknown item";

                    if (isVault)
                    {
                        _characterState.AddVaultItem(slot, itemData);
                        _logger.LogInformation("VAULT slot={Slot} item={Item}", slot, name);
                    }
                    else
                    {
                        _characterState.AddStoreItem(slot, itemData);
                        _logger.LogInformation("STORE slot={Slot} item={Item}", slot, name);
                    }

                    offset += itemSize;
                }

                if (isVault)
                {
                    _characterState.VaultLoaded = true;
                }
                else
                {
                    var storeView = _characterState.StoreItems
                        .OrderBy(k => k.Key)
                        .Select(kv => (kv.Key, _characterState.GetItemName(kv.Value), _characterState.GetShortDetails(kv.Value), kv.Value))
                        .ToList();
                    _client.ViewModel.SetNpcStoreItems(storeView);
                }

                _client.ViewModel.UpdateInventoryDisplay();
            }
            catch (Exception ex) { _logger.LogError(ex, "💥 Error parsing StoreItemList."); }
            return Task.CompletedTask;
        }

        [PacketHandler(0x33, PacketRouter.NoSubCode)] // NpcItemSellResult
        public Task HandleNpcItemSellResultAsync(Memory<byte> packet)
        {
            try
            {
                if (packet.Length >= 8)
                {
                    bool success = packet.Span[3] != 0;
                    uint money = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(packet.Span.Slice(4, 4));
                    if (success)
                    {
                        _characterState.UpdateInventoryZen(money);
                        _logger.LogInformation("💰 Item sold. Zen now {Money}.", money);
                        _client.ViewModel.AddLogMessage($"💰 Vendido. Zen: {money:N0}.", LogLevel.Information);
                        _client.ViewModel.UpdateInventoryDisplay();
                    }
                    else
                    {
                        _client.ViewModel.AddLogMessage("💰 No se pudo vender el item.", LogLevel.Warning);
                    }
                }
            }
            catch (Exception ex) { _logger.LogError(ex, "💥 Error parsing NpcItemSellResult."); }
            return Task.CompletedTask;
        }

        [PacketHandler(0x81, PacketRouter.NoSubCode)] // WarehouseItemList (vault)
        public Task HandleWarehouseItemListAsync(Memory<byte> packet)
        {
            try
            {
                _logger.LogInformation("🏦 Warehouse list packet ({Length} bytes): {Data}", packet.Length, Convert.ToHexString(packet.Span));
                _characterState.StoreOpen = true;
                _characterState.NpcWindowType = 2;
                _characterState.VaultLoaded = true;
            }
            catch (Exception ex) { _logger.LogError(ex, "💥 Error parsing WarehouseItemList."); }
            return Task.CompletedTask;
        }

        [PacketHandler(0x82, PacketRouter.NoSubCode)] // WarehouseMoneyUpdate / closed
        public Task HandleWarehouseMoneyAsync(Memory<byte> packet)
        {
            try
            {
                _logger.LogInformation("🏦 Warehouse money/close packet ({Length} bytes): {Data}", packet.Length, Convert.ToHexString(packet.Span));
                if (packet.Length >= 8)
                {
                    _characterState.VaultZen = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(packet.Span.Slice(4, 4));
                }
            }
            catch (Exception ex) { _logger.LogError(ex, "💥 Error parsing WarehouseMoney."); }
            return Task.CompletedTask;
        }

        [PacketHandler(0x83, PacketRouter.NoSubCode)] // Warehouse closed
        public Task HandleWarehouseClosedAsync(Memory<byte> packet)
        {
            try
            {
                _logger.LogInformation("🏦 Warehouse closed ({Data})", Convert.ToHexString(packet.Span));
            }
            catch (Exception ex) { _logger.LogError(ex, "💥 Error parsing WarehouseClosed."); }
            return Task.CompletedTask;
        }

        [PacketHandler(0x32, 0xFF)] // NpcItemBuyFailed
        public Task HandleNpcItemBuyFailedAsync(Memory<byte> packet)
        {
            _logger.LogWarning("🛒 Buy from NPC failed.");
            _client.ViewModel.AddLogMessage("🛒 Buy failed (not enough zen or invalid slot).", LogLevel.Warning);
            return Task.CompletedTask;
        }

        [PacketHandler(0x24, PacketRouter.NoSubCode)] // ItemMoved / ItemMoveRequestFailed
        public Task HandleItemMovedAsync(Memory<byte> packet)
        {
            try
            {
                if (packet.Length < 4) return Task.CompletedTask;
                if (packet.Span[3] == 0xFF)
                {
                    _characterState.ApplyItemMoveFailed();
                    _logger.LogWarning("📦 Item move request failed.");
                    _client.ViewModel.AddLogMessage("📦 Item move failed.", LogLevel.Warning);
                    _client.ViewModel.UpdateInventoryDisplay();
                    return Task.CompletedTask;
                }
                byte storage = packet.Span[3];
                byte slot = packet.Length > 4 ? packet.Span[4] : (byte)0;
                var itemData = packet.Length > 5 ? packet.Slice(5).ToArray() : Array.Empty<byte>();
                string itemName = itemData.Length > 0 ? (ItemDatabase.GetItemName(itemData) ?? "item") : "item";
                _characterState.ApplyItemMoved(storage, slot, itemData);
                _logger.LogInformation("📦 Item moved to storage {Storage} slot {Slot}: {Item}.", storage, slot, itemName);
                _client.ViewModel.AddLogMessage($"📦 Moved {itemName} -> slot {slot}.", LogLevel.Information);
                _client.ViewModel.UpdateInventoryDisplay();
            }
            catch (Exception ex) { _logger.LogError(ex, "💥 Error parsing ItemMoved."); }
            return Task.CompletedTask;
        }

        [PacketHandler(0x23, PacketRouter.NoSubCode)] // ItemDropResponse
        public Task HandleItemDropResponseAsync(Memory<byte> packet)
        {
            try
            {
                if (packet.Length < 5) return Task.CompletedTask;
                bool success = packet.Span[3] != 0;
                byte slot = packet.Span[4];
                if (success)
                {
                    _characterState.RemoveInventoryItem(slot);
                    _logger.LogInformation("🗑️ Item dropped from slot {Slot}.", slot);
                    _client.ViewModel.AddLogMessage($"🗑️ Dropped item from slot {slot}.", LogLevel.Information);
                }
                else
                {
                    _logger.LogWarning("🗑️ Drop failed for slot {Slot}.", slot);
                    _client.ViewModel.AddLogMessage($"🗑️ Drop failed for slot {slot}.", LogLevel.Warning);
                }
                _client.ViewModel.UpdateInventoryDisplay();
            }
            catch (Exception ex) { _logger.LogError(ex, "💥 Error parsing ItemDropResponse."); }
            return Task.CompletedTask;
        }

        [PacketHandler(0x28, PacketRouter.NoSubCode)] // ItemRemoved
        public Task HandleItemRemovedAsync(Memory<byte> packet)
        {
            try
            {
                if (packet.Length < 4) return Task.CompletedTask;
                byte slot = packet.Span[3];
                _characterState.RemoveInventoryItem(slot);
                _client.ViewModel.UpdateInventoryDisplay();
            }
            catch (Exception ex) { _logger.LogError(ex, "💥 Error parsing ItemRemoved."); }
            return Task.CompletedTask;
        }

        [PacketHandler(0xBF, 0x20)] // InventoryItemEquipResult
        public Task HandleInventoryItemEquipResultAsync(Memory<byte> packet)
        {
            try
            {
                if (packet.Length < 6) return Task.CompletedTask;
                byte slot = packet.Span[4];
                byte result = packet.Span[5];
                _logger.LogInformation("🧥 Equip result slot {Slot}: {Result}.", slot, result);
                _client.ViewModel.AddLogMessage($"🧥 Equip slot {slot} -> {(result == 0 ? "ok" : $"failed ({result})")}.", result == 0 ? LogLevel.Information : LogLevel.Warning);
            }
            catch (Exception ex) { _logger.LogError(ex, "💥 Error parsing InventoryItemEquipResult."); }
            return Task.CompletedTask;
        }

        [PacketHandler(0x29, PacketRouter.NoSubCode)] // ConsumeItemWithEffect
        public Task HandleConsumeItemWithEffectAsync(Memory<byte> packet)
        {
            try
            {
                if (packet.Length < 6) return Task.CompletedTask;
                byte type = packet.Span[3];
                ushort seconds = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(packet.Span.Slice(4, 2));
                _logger.LogInformation("🧪 Consumed item type {Type}, effect {Seconds}s.", type, seconds);
            }
            catch (Exception ex) { _logger.LogError(ex, "💥 Error parsing ConsumeItemWithEffect."); }
            return Task.CompletedTask;
        }

        [PacketHandler(0x11, PacketRouter.NoSubCode)] // ObjectHit (damage)
        public Task HandleObjectHitAsync(Memory<byte> packet)
        {
            try
            {
                var span = packet.Span;
                if (span.Length >= 10)
                {
                    ushort objectId = (ushort)((span[3] << 8) | span[4]);
                    ushort damage = (ushort)((span[5] << 8) | span[6]);
                    byte kind = span[7];
                    _logger.LogInformation("💥 ObjectHit: object=0x{ObjectId:X4} ({Dec}) damage={Damage} kind={Kind}",
                        objectId, objectId, damage, kind & 0x0F);
                    _client.ViewModel.ReportDamage(objectId, damage, (byte)(kind & 0x0F));
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "💥 Error parsing ObjectHit.");
            }
            return Task.CompletedTask;
        }

        [PacketHandler(0xF1, 0x00)] // GameServerEntered
        public Task HandleGameServerEnteredAsync(Memory<byte> packet)
        {
            try // Dodaj try-catch dla bezpieczeństwa
            {
                var entered = new GameServerEntered(packet); // Możesz odczytać dane, jeśli potrzebujesz
                _logger.LogInformation("➡️🚪 Received GameServerEntered (F1, 00) from GS (PlayerID: {PlayerId}). Requesting Login...", entered.PlayerId);
                // Wywołaj SendLoginRequest w kliencie
                _client.SendLoginRequest();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "💥 Error processing GameServerEntered (F1, 00).");
                // Możesz rozważyć ustawienie stanu na błąd lub rozłączenie
                _client.ViewModel.AddLogMessage("Error processing server welcome packet.", LogLevel.Error);
            }
            return Task.CompletedTask;
        }

        [PacketHandler(0xF1, 0x01)] // LoginResponse
        public Task HandleLoginResponseAsync(Memory<byte> packet)
        {
            try
            {
                var response = new LoginResponse(packet);
                _logger.LogInformation("🔑 Received LoginResponse: Result={Result} ({ResultByte:X2})", response.Success, (byte)response.Success);
                if (response.Success == LoginResponse.LoginResult.Okay)
                {
                    _logger.LogInformation("✅ Login successful! Requesting character list...");
                    Task.Run(() => _characterService.RequestCharacterListAsync());
                }
                else { _logger.LogWarning("❌ Login failed: {Reason}", response.Success); }
            }
            catch (Exception ex) { _logger.LogError(ex, "💥 Error parsing LoginResponse."); }
            return Task.CompletedTask;
        }

        [PacketHandler(0xF3, 0x00)] // CharacterList
        public Task HandleCharacterListAsync(Memory<byte> packet)
        {
            try
            {
                var characters = new List<(string Name, CharacterClassNumber Class)>();
                int characterDataSize = 0;
                int firstCharacterOffset = 0;
                byte characterCount = 0;

                // Determine sizes and offsets based on version (code unchanged here)
                switch (_targetVersion)
                {
                    case TargetProtocolVersion.Season6:
                        var charListS6 = new CharacterList(packet);
                        characterCount = charListS6.CharacterCount;
                        characterDataSize = MUnique.OpenMU.Network.Packets.ServerToClient.CharacterList.CharacterData.Length;
                        firstCharacterOffset = 8;
                        _logger.LogInformation("📜 Received character list (S6 Format): {Count} characters.", characterCount);
                        break;
                    case TargetProtocolVersion.Version097:
                        var charList097 = new CharacterList095(packet);
                        characterCount = charList097.CharacterCount;
                        characterDataSize = MUnique.OpenMU.Network.Packets.ServerToClient.CharacterList095.CharacterData.Length;
                        firstCharacterOffset = 5;
                        _logger.LogInformation("📜 Received character list (0.97/0.95 Format): {Count} characters.", characterCount);
                        break;
                    case TargetProtocolVersion.Version075:
                        var charList075 = new CharacterList075(packet);
                        characterCount = charList075.CharacterCount;
                        characterDataSize = MUnique.OpenMU.Network.Packets.ServerToClient.CharacterList075.CharacterData.Length;
                        firstCharacterOffset = 5;
                        _logger.LogInformation("📜 Received character list (0.75 Format): {Count} characters.", characterCount);
                        break;
                    default:
                        _logger.LogWarning("❓ Unsupported protocol version ({Version}) for CharacterList.", _targetVersion);
                        return Task.CompletedTask;
                }

                // Iterate and parse each character
                for (int i = 0; i < characterCount; i++)
                {
                    int offset = firstCharacterOffset + (i * characterDataSize);
                    if (offset + characterDataSize > packet.Length) { /* ... logging ... */ break; }
                    var characterDataMem = packet.Slice(offset, characterDataSize);
                    string name = "Unknown";
                    CharacterClassNumber parsedClass = CharacterClassNumber.DarkWizard;
                    int appearanceOffsetInData = 0;
                    int appearanceLength = 0;
                    int classValue = -1;

                    try
                    {
                        // Extract name and appearance info (code unchanged here)
                        switch (_targetVersion)
                        {
                            case TargetProtocolVersion.Season6:
                                var charDataS6 = new CharacterList.CharacterData(characterDataMem);
                                name = charDataS6.Name; appearanceOffsetInData = 15; appearanceLength = MUnique.OpenMU.Network.Packets.ServerToClient.CharacterList.CharacterData.Length - appearanceOffsetInData - 1; break;
                            case TargetProtocolVersion.Version097:
                                var charData097 = new CharacterList095.CharacterData(characterDataMem);
                                name = charData097.Name; appearanceOffsetInData = 15; appearanceLength = MUnique.OpenMU.Network.Packets.ServerToClient.CharacterList095.CharacterData.Length - appearanceOffsetInData; break;
                            case TargetProtocolVersion.Version075:
                                var charData075 = new CharacterList075.CharacterData(characterDataMem);
                                name = charData075.Name; appearanceOffsetInData = 14; appearanceLength = MUnique.OpenMU.Network.Packets.ServerToClient.CharacterList075.CharacterData.Length - appearanceOffsetInData; break;
                        }

                        if (appearanceOffsetInData + appearanceLength <= characterDataMem.Length && appearanceLength > 0)
                        {
                            ReadOnlySpan<byte> appearance = characterDataMem.Span.Slice(appearanceOffsetInData, appearanceLength);
                            byte appearanceByte0 = appearance[0];

                            // ***** POPRAWKA PARSOWANIA KLASY - ODCZYT BITÓW 3-7 *****
                            classValue = (appearanceByte0 >> 3) & 0b11111; // Przesuń o 3, maska 5 bitów
                            parsedClass = Map5BitClassValueToEnum(classValue); // Użyj nowego mapowania
                            // ***** KONIEC POPRAWKI PARSOWANIA KLASY *****

                            _logger.LogDebug("  -> Parsed Character: {Name} (Appearance[0]: {Byte0:X2}, ClassValue: {Value}, ParsedClass: {Parsed})", name, appearanceByte0, classValue, parsedClass);
                        }
                        else { _logger.LogWarning("Appearance data invalid for character '{Name}' at index {Index}...", name, i); }

                        characters.Add((name, parsedClass));
                        _logger.LogDebug("  -> Added Character: {Name} ({Class})", name, CharacterClassDatabase.GetClassName(parsedClass));
                    }
                    catch (Exception ex) { /* ... logging ... */ }
                } // Koniec pętli for

                if (characters.Count > 0) { Task.Run(() => _client.SelectCharacterInteractivelyAsync(characters)); }
                else { _logger.LogWarning("👤 No characters found on the account or failed to parse any."); }
            }
            catch (Exception ex) { _logger.LogError(ex, "💥 Error processing CharacterList packet (F3, 00)."); }
            return Task.CompletedTask;
        }

        /// <summary>
        /// Mapuje 5-bitową wartość liczbową klasy (z bitów 3-7 Appearance[0]) na enum CharacterClassNumber.
        /// Używa wartości liczbowych z CharacterClassNumber enum.
        /// </summary>
        private CharacterClassNumber Map5BitClassValueToEnum(int classValue)
        {
            // Wartości liczbowe klas bazowych z CharacterClassNumber enum:
            // DW = 0 (00000b)
            // DK = 4 (00100b)
            // Elf = 8 (01000b)
            // MG = 12 (01100b)
            // DL = 16 (10000b)
            // SU = 20 (10100b)
            // RF = 24 (11000b)
            // SM = 2 (00010b) - druga klasa DW
            // BK = 6 (00110b) - druga klasa DK
            // ME = 10 (01010b) - druga klasa Elf
            // BS = 22 (10110b) - druga klasa SU
            // etc.

            // Mapowanie bierze pod uwagę wartości liczbowe z ENUM, a nie tylko indeksy bazowe 0-6
            return classValue switch
            {
                (int)CharacterClassNumber.DarkWizard => CharacterClassNumber.DarkWizard,
                (int)CharacterClassNumber.SoulMaster => CharacterClassNumber.SoulMaster,
                (int)CharacterClassNumber.GrandMaster => CharacterClassNumber.GrandMaster,

                (int)CharacterClassNumber.DarkKnight => CharacterClassNumber.DarkKnight,
                (int)CharacterClassNumber.BladeKnight => CharacterClassNumber.BladeKnight,
                (int)CharacterClassNumber.BladeMaster => CharacterClassNumber.BladeMaster,

                (int)CharacterClassNumber.FairyElf => CharacterClassNumber.FairyElf,
                (int)CharacterClassNumber.MuseElf => CharacterClassNumber.MuseElf,
                (int)CharacterClassNumber.HighElf => CharacterClassNumber.HighElf,

                (int)CharacterClassNumber.MagicGladiator => CharacterClassNumber.MagicGladiator,
                (int)CharacterClassNumber.DuelMaster => CharacterClassNumber.DuelMaster,

                (int)CharacterClassNumber.DarkLord => CharacterClassNumber.DarkLord,
                (int)CharacterClassNumber.LordEmperor => CharacterClassNumber.LordEmperor,

                (int)CharacterClassNumber.Summoner => CharacterClassNumber.Summoner,
                (int)CharacterClassNumber.BloodySummoner => CharacterClassNumber.BloodySummoner,
                (int)CharacterClassNumber.DimensionMaster => CharacterClassNumber.DimensionMaster,

                (int)CharacterClassNumber.RageFighter => CharacterClassNumber.RageFighter,
                (int)CharacterClassNumber.FistMaster => CharacterClassNumber.FistMaster,

                // Jeśli wartość nie pasuje do żadnej znanej klasy, zwróć domyślną
                _ => CharacterClassNumber.DarkWizard
            };
        }

        [PacketHandler(0x0F, PacketRouter.NoSubCode)] // WeatherStatusUpdate
        public Task HandleWeatherStatusUpdateAsync(Memory<byte> packet)
        {
            try
            {
                var weather = new WeatherStatusUpdate(packet);
                _logger.LogInformation("☀️ Weather: {Weather}, Variation: {Variation}", weather.Weather, weather.Variation);
            }
            catch (Exception ex) { _logger.LogError(ex, "💥 Error parsing WeatherStatusUpdate (0F)."); }
            return Task.CompletedTask;
        }

        [PacketHandler(0x0B, PacketRouter.NoSubCode)] // MapEventState
        public Task HandleMapEventStateAsync(Memory<byte> packet)
        {
            try
            {
                var eventState = new MapEventState(packet);
                _logger.LogInformation("🎉 Map Event State: Event={Event}, Enabled={Enabled}", eventState.Event, eventState.Enable);
            }
            catch (Exception ex) { _logger.LogError(ex, "💥 Error parsing MapEventState (0B)."); }
            return Task.CompletedTask;
        }

        [PacketHandler(0xC0, PacketRouter.NoSubCode)] // MessengerInitialization
        public Task HandleMessengerInitializationAsync(Memory<byte> packet)
        {
            try
            {
                var init = new MessengerInitialization(packet);
                _logger.LogInformation("✉️ Received MessengerInitialization: Letters={Letters}/{MaxLetters}, Friends={Friends}", init.LetterCount, init.MaximumLetterCount, init.FriendCount);
            }
            catch (Exception ex) { _logger.LogError(ex, "💥 Error parsing MessengerInitialization (C0)."); }
            return Task.CompletedTask;
        }

        [PacketHandler(0xA0, PacketRouter.NoSubCode)] // LegacyQuestStateList
        public Task HandleLegacyQuestStateListAsync(Memory<byte> packet)
        {
            try
            {
                var questList = new LegacyQuestStateList(packet);
                _logger.LogInformation("📜 Received LegacyQuestStateList: {Count} quests.", questList.QuestCount);
            }
            catch (Exception ex) { _logger.LogError(ex, "💥 Error parsing LegacyQuestStateList (A0)."); }
            return Task.CompletedTask;
        }

        [PacketHandler(0xF6, 0x1A)] // QuestStateList
        public Task HandleQuestStateListAsync(Memory<byte> packet)
        {
            try
            {
                var stateList = new QuestStateList(packet);
                _logger.LogInformation("❓ Received QuestStateList: {Count} active/completed quests. Raw={Data}", stateList.QuestCount, Convert.ToHexString(packet.Span));
            }
            catch (Exception ex) { _logger.LogError(ex, "💥 Error parsing QuestStateList (F6, 1A)."); }
            return Task.CompletedTask;
        }

        [PacketHandler(0xA4, 0x00)] // LegacyQuestMonsterKillInfo (quest kill counts)
        public Task HandleLegacyQuestMonsterKillInfoAsync(Memory<byte> packet)
        {
            try
            {
                if (packet.Length < 8) return Task.CompletedTask;
                byte result = packet.Span[4];
                byte questIndex = packet.Span[5];
                var kills = new List<(uint Monster, uint Count)>();
                int offset = 8;
                while (offset + 8 <= packet.Length)
                {
                    uint monster = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(packet.Span.Slice(offset, 4));
                    uint count = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(packet.Span.Slice(offset + 4, 4));
                    if (monster != 0 || count != 0) kills.Add((monster, count));
                    offset += 8;
                }
                _logger.LogInformation("📜 LegacyQuestMonsterKillInfo: result={Result}, quest={Quest}, kills={Kills} raw={Data}",
                    result, questIndex, string.Join(", ", kills.Select(k => $"{k.Monster}:{k.Count}")), Convert.ToHexString(packet.Span));
                _client.UpdateQuestKillInfo(result, questIndex, kills);
            }
            catch (Exception ex) { _logger.LogError(ex, "💥 Error parsing LegacyQuestMonsterKillInfo (A4, 00)."); }
            return Task.CompletedTask;
        }

        [PacketHandler(0x53, PacketRouter.NoSubCode)] // GuildKickResponse (own request result)
        public Task HandleGuildKickResponseAsync(Memory<byte> packet)
        {
            try
            {
                byte result = packet.Length >= 4 ? packet.Span[3] : (byte)255;
                string resultText = result switch
                {
                    0 => "FailedPasswordIncorrect (código/password incorrecto)",
                    1 => "KickSucceeded",
                    2 => "KickFailedBecausePlayerIsNotGuildMaster",
                    3 => "Failed",
                    4 => "GuildDisband",
                    5 => "GuildMemberWithdrawn",
                    _ => $"Unknown({result})",
                };
                _logger.LogInformation("🛡️ GuildKickResponse result={Result} ({Text})", result, resultText);
                _client.ViewModel.AddLogMessage($"🛡️ GuildKickResponse: {resultText}", result is 1 or 4 or 5 ? LogLevel.Information : LogLevel.Warning);
            }
            catch (Exception ex) { _logger.LogError(ex, "💥 Error parsing GuildKickResponse (53)."); }
            return Task.CompletedTask;
        }

        [PacketHandler(0xBA, PacketRouter.NoSubCode)] // SkillStageUpdate (Nova charge stages)
        public Task HandleSkillStageUpdateAsync(Memory<byte> packet)
        {
            try
            {
                if (packet.Length >= 7)
                {
                    ushort objectId = System.Buffers.Binary.BinaryPrimitives.ReadUInt16BigEndian(packet.Span.Slice(3, 2));
                    byte skillNumber = packet.Span[5];
                    byte stage = packet.Span[6];
                    _logger.LogInformation("🔋 SkillStageUpdate: object={ObjectId:X4}, skill={SkillNumber}, stage={Stage}", objectId, skillNumber, stage);
                    _client.ViewModel.AddLogMessage($"🔋 Carga de skill {skillNumber}: etapa {stage}", LogLevel.Debug);
                }
            }
            catch (Exception ex) { _logger.LogError(ex, "💥 Error parsing SkillStageUpdate (BA)."); }
            return Task.CompletedTask;
        }

        // Add other miscellaneous handlers here (e.g., Guild related, Event related if not complex enough for own handler)
    }
}