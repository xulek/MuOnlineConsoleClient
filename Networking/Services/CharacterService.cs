using System.Buffers;
using Microsoft.Extensions.Logging;
using MUnique.OpenMU.Network;
using MuOnlineConsole.Networking.PacketHandling; // For PacketBuilder

namespace MuOnlineConsole.Networking.Services
{
    /// <summary>
    ///  Service class responsible for handling and sending character-related network packets to the game server.
    ///  This includes requests for character lists, character selection, movement commands, and animation requests.
    /// </summary>
    public class CharacterService
    {
        private readonly ConnectionManager _connectionManager; // Manages the network connection
        private readonly ILogger<CharacterService> _logger; // Logger for this service

        /// <summary>
        /// Initializes a new instance of the <see cref="CharacterService"/> class.
        /// </summary>
        /// <param name="connectionManager">The connection manager instance to use for sending packets.</param>
        /// <param name="logger">The logger instance for logging service operations and errors.</param>
        public CharacterService(ConnectionManager connectionManager, ILogger<CharacterService> logger)
        {
            _connectionManager = connectionManager;
            _logger = logger;
        }

        /// <summary>
        /// Sends a request to the server to retrieve the list of characters for the logged-in account.
        /// </summary>
        /// <returns>A Task representing the asynchronous operation.</returns>
        public async Task RequestCharacterListAsync()
        {
            if (!_connectionManager.IsConnected)
            {
                _logger.LogError("🔒 No connection – cannot send character list request.");
                return; // Exit if not connected
            }

            _logger.LogInformation("📜 Sending RequestCharacterList packet...");
            try
            {
                // Use PacketBuilder to create and send the RequestCharacterList packet
                await _connectionManager.Connection.SendAsync(() =>
                    PacketBuilder.BuildRequestCharacterListPacket(_connectionManager.Connection.Output)
                );
                _logger.LogInformation("✔️ RequestCharacterList packet sent.");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "💥 Error while sending RequestCharacterList packet.");
            }
        }

        /// <summary>
        /// Sends a request to the server to select a character with the given name.
        /// </summary>
        /// <param name="characterName">The name of the character to select.</param>
        /// <returns>A Task representing the asynchronous operation.</returns>
        public async Task SelectCharacterAsync(string characterName)
        {
            if (!_connectionManager.IsConnected)
            {
                _logger.LogError("🔒 No connection – cannot send character selection request.");
                return; // Exit if not connected
            }

            _logger.LogInformation("👤 Sending SelectCharacter packet for character '{CharacterName}'...", characterName);
            try
            {
                // Use PacketBuilder to create and send the SelectCharacter packet
                await _connectionManager.Connection.SendAsync(() =>
                    PacketBuilder.BuildSelectCharacterPacket(_connectionManager.Connection.Output, characterName)
                );
                _logger.LogInformation("✔️ SelectCharacter packet sent.");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "💥 Error while sending SelectCharacter packet.");
            }
        }

        /// <summary>
        /// Sends a request to the server for an instant move to the specified coordinates.
        /// </summary>
        /// <param name="x">The target X-coordinate.</param>
        /// <param name="y">The target Y-coordinate.</param>
        /// <returns>A Task representing the asynchronous operation.</returns>
        public async Task SendInstantMoveRequestAsync(byte x, byte y)
        {
            if (!_connectionManager.IsConnected)
            {
                _logger.LogError("🔒 No connection – cannot send move request.");
                return; // Exit if not connected
            }
            _logger.LogInformation("🏃 Sending InstantMove packet to ({X},{Y})...", x, y);
            try
            {
                // Use PacketBuilder to create and send the InstantMoveRequest packet
                await _connectionManager.Connection.SendAsync(() =>
                    PacketBuilder.BuildInstantMoveRequestPacket(_connectionManager.Connection.Output, x, y)
                );
                _logger.LogInformation("✔️ InstantMove packet sent.");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "💥 Error while sending InstantMove packet.");
            }
        }

        /// <summary>
        /// Sends a GuildKickPlayerRequest (C1 53). Sending the own character name leaves the guild.
        /// </summary>
        public async Task SendGuildKickPlayerRequestAsync(string playerName, string securityCode)
        {
            if (!_connectionManager.IsConnected)
            {
                _logger.LogError("🔒 No connection – cannot send GuildKickPlayerRequest.");
                return;
            }
            _logger.LogInformation("🛡️ Sending GuildKickPlayerRequest for {PlayerName}...", playerName);
            try
            {
                await _connectionManager.Connection.SendAsync(() =>
                    PacketBuilder.BuildGuildKickPlayerRequestPacket(_connectionManager.Connection.Output, playerName, securityCode)
                );
                _logger.LogInformation("✔️ GuildKickPlayerRequest sent.");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "💥 Error while sending GuildKickPlayerRequest.");
            }
        }

        /// <summary>
        /// Talks to an NPC (opens its dialog).
        /// </summary>
        public async Task SendTalkToNpcAsync(ushort npcId)
        {
            if (!_connectionManager.IsConnected)
            {
                _logger.LogError("🔒 No connection – cannot talk to NPC.");
                return;
            }

            try
            {
                await _connectionManager.Connection.SendAsync(() =>
                    PacketBuilder.BuildTalkToNpcPacket(_connectionManager.Connection.Output, npcId));
                _logger.LogInformation("🗨️ TalkToNpc sent for NPC {NpcId:X4}.", npcId);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "💥 Error while sending TalkToNpc.");
            }
        }

        /// <summary>
        /// Sends a public chat message.
        /// </summary>
        public async Task SendPublicChatAsync(string characterName, string message)
        {
            if (!_connectionManager.IsConnected)
            {
                _logger.LogError("🔒 No connection – cannot send chat.");
                return;
            }

            try
            {
                await _connectionManager.Connection.SendAsync(() =>
                    PacketBuilder.BuildPublicChatPacket(_connectionManager.Connection.Output, characterName, message));
                _logger.LogInformation("💬 Chat sent: {Message}", message);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "💥 Error while sending chat message.");
            }
        }

        /// <summary>
        /// Sends a whisper to a specific player.
        /// </summary>
        public async Task SendWhisperAsync(string receiverName, string message)
        {
            if (!_connectionManager.IsConnected)
            {
                _logger.LogError("🔒 No connection – cannot send whisper.");
                return;
            }

            try
            {
                await _connectionManager.Connection.SendAsync(() =>
                    PacketBuilder.BuildWhisperPacket(_connectionManager.Connection.Output, receiverName, message));
                _logger.LogInformation("💬 Whisper to {Receiver}: {Message}", receiverName, message);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "💥 Error while sending whisper.");
            }
        }

        /// <summary>
        /// Sends a melee attack (HitRequest) against the specified target object.
        /// </summary>
        public async Task SendHitRequestAsync(ushort targetId, byte attackAnimation, byte direction)
        {
            if (!_connectionManager.IsConnected)
            {
                _logger.LogError("🔒 No connection – cannot send hit request.");
                return;
            }
            _logger.LogInformation("⚔️ Sending HitRequest to target {TargetId:X4} (anim {Anim}, dir {Dir})...", targetId, attackAnimation, direction);
            try
            {
                await _connectionManager.Connection.SendAsync(() =>
                    PacketBuilder.BuildHitRequestPacket(_connectionManager.Connection.Output, targetId, attackAnimation, direction)
                );
                _logger.LogInformation("✔️ HitRequest sent.");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "💥 Error while sending HitRequest.");
            }
        }

        /// <summary>
        /// Sends a targeted skill cast against the specified target object.
        /// </summary>
        public async Task SendTargetedSkillAsync(ushort skillId, ushort targetId)
        {
            if (!_connectionManager.IsConnected)
            {
                _logger.LogError("🔒 No connection – cannot send skill request.");
                return;
            }
            _logger.LogInformation("✨ Sending TargetedSkill id {SkillId} to target {TargetId:X4}...", skillId, targetId);
            try
            {
                await _connectionManager.Connection.SendAsync(() =>
                    PacketBuilder.BuildTargetedSkillPacket(_connectionManager.Connection.Output, skillId, targetId)
                );
                _logger.LogInformation("✔️ TargetedSkill sent.");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "💥 Error while sending TargetedSkill.");
            }
        }

        /// <summary>
        /// Sends ClientReadyAfterMapChange (C1 F3 12), which lets the server re-add the player after a warp.
        /// </summary>
        public async Task SendClientReadyAfterMapChangeAsync()
        {
            if (!_connectionManager.IsConnected)
            {
                return;
            }
            try
            {
                await _connectionManager.Connection.SendAsync(() =>
                    PacketBuilder.BuildClientReadyAfterMapChangePacket(_connectionManager.Connection.Output)
                );
                _logger.LogInformation("✔️ ClientReadyAfterMapChange sent.");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "💥 Error while sending ClientReadyAfterMapChange.");
            }
        }

        /// <summary>
        /// Sends a warp command (C1 8E 02) using an index of the server warp list.
        /// </summary>
        public async Task SendWarpCommandAsync(ushort warpInfoIndex)
        {
            if (!_connectionManager.IsConnected)
            {
                _logger.LogError("🔒 No connection – cannot send warp command.");
                return;
            }
            _logger.LogInformation("🌀 Sending WarpCommand index {Index}...", warpInfoIndex);
            try
            {
                await _connectionManager.Connection.SendAsync(() =>
                    PacketBuilder.BuildWarpCommandPacket(_connectionManager.Connection.Output, warpInfoIndex)
                );
                _logger.LogInformation("✔️ WarpCommand sent.");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "💥 Error while sending WarpCommand.");
            }
        }

        /// <summary>
        /// Sends an EnterGateRequest with gate 0 for the Wizard Teleport skill to a map coordinate.
        /// </summary>
        public async Task SendEnterGateRequestAsync(ushort gateNumber, byte targetX, byte targetY)
        {
            if (!_connectionManager.IsConnected)
            {
                _logger.LogError("🔒 No connection – cannot send EnterGateRequest.");
                return;
            }
            _logger.LogInformation("🌀 Sending EnterGateRequest gate {Gate} target ({X},{Y})...", gateNumber, targetX, targetY);
            try
            {
                await _connectionManager.Connection.SendAsync(() =>
                    PacketBuilder.BuildEnterGateRequestPacket(_connectionManager.Connection.Output, gateNumber, targetX, targetY)
                );
                _logger.LogInformation("✔️ EnterGateRequest sent.");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "💥 Error while sending EnterGateRequest.");
            }
        }

        /// <summary>
        /// Sends an area skill cast (C3 1E) for area skills like Evil Spirit, Hellfire, Flame, etc.
        /// </summary>
        public async Task SendAreaSkillAsync(ushort skillId, byte targetX, byte targetY, byte rotation, ushort extraTargetId, byte animationCounter = 0)
        {
            if (!_connectionManager.IsConnected)
            {
                _logger.LogError("🔒 No connection – cannot send area skill request.");
                return;
            }
            _logger.LogInformation("✨ Sending AreaSkill id {SkillId} at ({X},{Y}) rot {Rot} extraTarget {TargetId:X4}...", skillId, targetX, targetY, rotation, extraTargetId);
            try
            {
                await _connectionManager.Connection.SendAsync(() =>
                    PacketBuilder.BuildAreaSkillPacket(_connectionManager.Connection.Output, skillId, targetX, targetY, rotation, extraTargetId, animationCounter)
                );
                _logger.LogInformation("✔️ AreaSkill sent.");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "💥 Error while sending AreaSkill.");
            }
        }

        /// <summary>
        /// Sends an item move request (move/equip/unequip/trade item).
        /// </summary>
        public async Task SendItemMoveAsync(byte fromStorage, byte fromSlot, byte[] itemData, byte toStorage, byte toSlot)
        {
            if (!_connectionManager.IsConnected)
            {
                _logger.LogError("🔒 No connection – cannot send item move request.");
                return;
            }
            _logger.LogInformation("📦 Moving item slot {FromSlot} (storage {FromStorage}) -> slot {ToSlot} (storage {ToStorage})...", fromSlot, fromStorage, toSlot, toStorage);
            try
            {
                await _connectionManager.Connection.SendAsync(() =>
                    PacketBuilder.BuildItemMoveRequestPacket(_connectionManager.Connection.Output, fromStorage, fromSlot, itemData, toStorage, toSlot)
                );
                _logger.LogInformation("✔️ ItemMoveRequest sent.");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "💥 Error while sending ItemMoveRequest.");
            }
        }

        /// <summary>
        /// Sends an inventory item equip request (BF 20).
        /// </summary>
        public async Task SendInventoryItemEquipAsync(byte inventorySlot, byte value)
        {
            if (!_connectionManager.IsConnected)
            {
                _logger.LogError("🔒 No connection – cannot send equip request.");
                return;
            }
            _logger.LogInformation("🧥 Sending InventoryItemEquip slot {Slot} (value {Value})...", inventorySlot, value);
            try
            {
                await _connectionManager.Connection.SendAsync(() =>
                    PacketBuilder.BuildInventoryItemEquipRequestPacket(_connectionManager.Connection.Output, inventorySlot, value)
                );
                _logger.LogInformation("✔️ InventoryItemEquip sent.");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "💥 Error while sending InventoryItemEquip.");
            }
        }

        /// <summary>
        /// Sends a consume item request (potion/jewel/fruit).
        /// </summary>
        public async Task SendConsumeItemAsync(byte itemSlot, byte targetSlot = 0xFF, byte fruitUsage = 0)
        {
            if (!_connectionManager.IsConnected)
            {
                _logger.LogError("🔒 No connection – cannot send consume item request.");
                return;
            }
            _logger.LogInformation("🧪 Sending ConsumeItem slot {Slot} (target {Target})...", itemSlot, targetSlot);
            try
            {
                await _connectionManager.Connection.SendAsync(() =>
                    PacketBuilder.BuildConsumeItemRequestPacket(_connectionManager.Connection.Output, itemSlot, targetSlot, fruitUsage)
                );
                _logger.LogInformation("✔️ ConsumeItem sent.");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "💥 Error while sending ConsumeItem.");
            }
        }

        /// <summary>
        /// Sends a drop item request.
        /// </summary>
        public async Task SendDropItemAsync(byte x, byte y, byte itemSlot)
        {
            if (!_connectionManager.IsConnected)
            {
                _logger.LogError("🔒 No connection – cannot drop item.");
                return;
            }
            _logger.LogInformation("🗑️ Dropping item slot {Slot} at ({X},{Y})...", itemSlot, x, y);
            try
            {
                await _connectionManager.Connection.SendAsync(() =>
                    PacketBuilder.BuildDropItemRequestPacket(_connectionManager.Connection.Output, x, y, itemSlot)
                );
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "💥 Error while dropping item.");
            }
        }

        /// <summary>
        /// Sends a respawn request after death.
        /// </summary>
        public async Task SendRespawnRequestAsync()
        {
            if (!_connectionManager.IsConnected)
            {
                _logger.LogError("🔒 No connection – cannot respawn.");
                return;
            }
            _logger.LogInformation("⚰️ Sending respawn request...");
            try
            {
                await _connectionManager.Connection.SendAsync(() =>
                    PacketBuilder.BuildRespawnRequestPacket(_connectionManager.Connection.Output)
                );
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "💥 Error while sending respawn request.");
            }
        }

        /// <summary>
        /// Sends a party invite response (accept/decline).
        /// </summary>
        public async Task SendPartyInviteResponseAsync(bool accepted, ushort requesterId)
        {
            if (!_connectionManager.IsConnected)
            {
                _logger.LogError("🔒 No connection – cannot send party response.");
                return;
            }
            _logger.LogInformation("👥 Sending PartyInviteResponse accepted={Accepted} requester={Requester}...", accepted, requesterId);
            try
            {
                await _connectionManager.Connection.SendAsync(() =>
                    PacketBuilder.BuildPartyInviteResponsePacket(_connectionManager.Connection.Output, accepted, requesterId)
                );
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "💥 Error while sending PartyInviteResponse.");
            }
        }

        /// <summary>
        /// Requests the legacy quest state list.
        /// </summary>
        public async Task SendLegacyQuestStateRequestAsync()
        {
            if (!_connectionManager.IsConnected) return;
            try
            {
                await _connectionManager.Connection.SendAsync(() =>
                    PacketBuilder.BuildLegacyQuestStateRequestPacket(_connectionManager.Connection.Output)
                );
                _logger.LogInformation("📜 Legacy quest state request sent.");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "💥 Error while requesting legacy quest state.");
            }
        }

        /// <summary>
        /// Sends a legacy quest state change (start/complete/cancel).
        /// </summary>
        public async Task SendLegacyQuestStateSetRequestAsync(byte questNumber, byte newState)
        {
            if (!_connectionManager.IsConnected) return;
            try
            {
                await _connectionManager.Connection.SendAsync(() =>
                    PacketBuilder.BuildLegacyQuestStateSetRequestPacket(_connectionManager.Connection.Output, questNumber, newState)
                );
                _logger.LogInformation("📜 Legacy quest state set sent: quest={Quest} state={State}.", questNumber, newState);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "💥 Error while setting legacy quest state.");
            }
        }

        /// <summary>
        /// Sends an NPC action request sub-packet (e.g. enter quest maps).
        /// </summary>
        public async Task SendNpcActionRequestAsync(byte subCode)
        {
            if (!_connectionManager.IsConnected) return;
            try
            {
                await _connectionManager.Connection.SendAsync(() =>
                    PacketBuilder.BuildNpcActionRequestPacket(_connectionManager.Connection.Output, subCode)
                );
                _logger.LogInformation("🗨️ NPC action request sent: subcode={SubCode}.", subCode);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "💥 Error while sending NPC action request.");
            }
        }

        /// <summary>
        /// Requests the current party list.
        /// </summary>
        public async Task SendPartyListRequestAsync()
        {
            if (!_connectionManager.IsConnected) return;
            try
            {
                await _connectionManager.Connection.SendAsync(() =>
                    PacketBuilder.BuildPartyListRequestPacket(_connectionManager.Connection.Output)
                );
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "💥 Error while requesting party list.");
            }
        }

        /// <summary>
        /// Requests a full inventory refresh.
        /// </summary>
        public async Task SendInventoryRequestAsync()
        {
            if (!_connectionManager.IsConnected)
            {
                _logger.LogError("🔒 No connection – cannot request inventory.");
                return;
            }
            try
            {
                await _connectionManager.Connection.SendAsync(() =>
                    PacketBuilder.BuildInventoryRequestPacket(_connectionManager.Connection.Output)
                );
                _logger.LogInformation("🎒 Inventory request sent.");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "💥 Error while requesting inventory.");
            }
        }

        /// <summary>
        /// Sends a buy-from-NPC request.
        /// </summary>
        public async Task SendBuyItemFromNpcAsync(byte npcItemSlot)
        {
            if (!_connectionManager.IsConnected)
            {
                _logger.LogError("🔒 No connection – cannot send buy request.");
                return;
            }
            _logger.LogInformation("🛒 Sending BuyItemFromNpc slot {Slot}...", npcItemSlot);
            try
            {
                await _connectionManager.Connection.SendAsync(() =>
                    PacketBuilder.BuildBuyItemFromNpcRequestPacket(_connectionManager.Connection.Output, npcItemSlot)
                );
                _logger.LogInformation("✔️ BuyItemFromNpc sent.");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "💥 Error while sending BuyItemFromNpc.");
            }
        }

        /// <summary>
        /// Sends a sell-to-NPC request.
        /// </summary>
        public async Task SendSellItemToNpcAsync(byte inventorySlot)
        {
            if (!_connectionManager.IsConnected)
            {
                _logger.LogError("🔒 No connection – cannot send sell request.");
                return;
            }
            _logger.LogInformation("💰 Sending SellItemToNpc slot {Slot}...", inventorySlot);
            try
            {
                await _connectionManager.Connection.SendAsync(() =>
                    PacketBuilder.BuildSellItemToNpcRequestPacket(_connectionManager.Connection.Output, inventorySlot)
                );
                _logger.LogInformation("✔️ SellItemToNpc sent.");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "💥 Error while sending SellItemToNpc.");
            }
        }

        private async Task SendSimpleAsync(string name, Func<IBufferWriter<byte>, int> build)
        {
            if (!_connectionManager.IsConnected)
            {
                _logger.LogError("🔒 No connection – cannot send {Name}.", name);
                return;
            }

            try
            {
                await _connectionManager.Connection.SendAsync(() => build(_connectionManager.Connection.Output));
                _logger.LogInformation("✔️ {Name} sent.", name);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "💥 Error while sending {Name}.", name);
            }
        }

        /// <summary>Closes the currently open NPC dialog.</summary>
        public Task SendCloseNpcDialogAsync()
            => SendSimpleAsync("CloseNpcDialog", w => PacketBuilder.BuildCloseNpcDialogPacket(w));

        /// <summary>Opens the warehouse (vault) window.</summary>
        public Task SendWarehouseRequestAsync()
            => SendSimpleAsync("WarehouseRequest", w => PacketBuilder.BuildWarehouseRequestPacket(w));

        /// <summary>Stores the item of the given inventory slot into the warehouse.</summary>
        public Task SendWarehouseStoreItemAsync(byte inventorySlot)
            => SendSimpleAsync($"WarehouseStoreItem slot {inventorySlot}", w => PacketBuilder.BuildWarehouseStoreItemPacket(w, inventorySlot));

        /// <summary>Takes the item of the given warehouse slot back into the inventory.</summary>
        public Task SendWarehouseGetItemAsync(byte warehouseSlot)
            => SendSimpleAsync($"WarehouseGetItem slot {warehouseSlot}", w => PacketBuilder.BuildWarehouseGetItemPacket(w, warehouseSlot));

        /// <summary>Asks the chaos machine to execute a mix.</summary>
        public Task SendChaosMachineMixAsync(byte mixType)
            => SendSimpleAsync($"ChaosMachineMix type {mixType}", w => PacketBuilder.BuildChaosMachineMixRequest(w, mixType));

        /// <summary>Closes the chaos machine crafting dialog.</summary>
        public Task SendCloseCraftingDialogAsync()
            => SendSimpleAsync("CloseCraftingDialog", w => PacketBuilder.BuildCloseCraftingDialogPacket(w));

        /// <summary>Combines or disbands jewel stacks at Lahap.</summary>
        public Task SendLahapJewelMixAsync(byte operation, byte itemType, byte stackSize, byte sourceSlot)
            => SendSimpleAsync($"LahapJewelMix op {operation} item {itemType} stack {stackSize}",
                w => PacketBuilder.BuildLahapJewelMixRequest(w, operation, itemType, stackSize, sourceSlot));

        /// <summary>Sends a party invite to another player.</summary>
        public Task SendPartyInviteAsync(ushort playerId)
            => SendSimpleAsync($"PartyInvite to {playerId:X4}", w => PacketBuilder.BuildPartyInviteRequestPacket(w, playerId));

        /// <summary>
        /// Sends a trade request to another player.
        /// </summary>
        public async Task SendTradeRequestAsync(ushort playerId)
        {
            if (!_connectionManager.IsConnected)
            {
                _logger.LogError("🔒 No connection – cannot send trade request.");
                return;
            }
            _logger.LogInformation("🤝 Sending TradeRequest to player {PlayerId}...", playerId);
            try
            {
                await _connectionManager.Connection.SendAsync(() =>
                    PacketBuilder.BuildTradeRequestPacket(_connectionManager.Connection.Output, playerId)
                );
                _logger.LogInformation("✔️ TradeRequest sent.");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "💥 Error while sending TradeRequest.");
            }
        }

        /// <summary>
        /// Sends a trade request response (accept/decline).
        /// </summary>
        public async Task SendTradeResponseAsync(bool accepted)
        {
            if (!_connectionManager.IsConnected)
            {
                _logger.LogError("🔒 No connection – cannot send trade response.");
                return;
            }
            _logger.LogInformation("🤝 Sending TradeResponse accepted={Accepted}...", accepted);
            try
            {
                await _connectionManager.Connection.SendAsync(() =>
                    PacketBuilder.BuildTradeRequestResponsePacket(_connectionManager.Connection.Output, accepted)
                );
                _logger.LogInformation("✔️ TradeResponse sent.");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "💥 Error while sending TradeResponse.");
            }
        }

        /// <summary>
        /// Sends the amount of zen to put into the trade.
        /// </summary>
        public async Task SendSetTradeMoneyAsync(uint amount)
        {
            if (!_connectionManager.IsConnected)
            {
                _logger.LogError("🔒 No connection – cannot send trade money.");
                return;
            }
            _logger.LogInformation("💰 Sending SetTradeMoney {Amount}...", amount);
            try
            {
                await _connectionManager.Connection.SendAsync(() =>
                    PacketBuilder.BuildSetTradeMoneyPacket(_connectionManager.Connection.Output, amount)
                );
                _logger.LogInformation("✔️ SetTradeMoney sent.");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "💥 Error while sending SetTradeMoney.");
            }
        }

        /// <summary>
        /// Sends the trade button state (accept/confirm).
        /// </summary>
        public async Task SendTradeButtonStateAsync(byte state)
        {
            if (!_connectionManager.IsConnected)
            {
                _logger.LogError("🔒 No connection – cannot send trade button state.");
                return;
            }
            _logger.LogInformation("🤝 Sending TradeButtonState {State}...", state);
            try
            {
                await _connectionManager.Connection.SendAsync(() =>
                    PacketBuilder.BuildTradeButtonStatePacket(_connectionManager.Connection.Output, state)
                );
                _logger.LogInformation("✔️ TradeButtonState sent.");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "💥 Error while sending TradeButtonState.");
            }
        }

        /// <summary>
        /// Sends a trade cancel request.
        /// </summary>
        public async Task SendTradeCancelAsync()
        {
            if (!_connectionManager.IsConnected)
            {
                _logger.LogError("🔒 No connection – cannot send trade cancel.");
                return;
            }
            _logger.LogInformation("🤝 Sending TradeCancel...");
            try
            {
                await _connectionManager.Connection.SendAsync(() =>
                    PacketBuilder.BuildTradeCancelPacket(_connectionManager.Connection.Output)
                );
                _logger.LogInformation("✔️ TradeCancel sent.");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "💥 Error while sending TradeCancel.");
            }
        }

        /// <summary>
        /// Sends a request to the server to play an animation.
        /// </summary>
        /// <param name="rotation">The rotation direction for the animation.</param>
        /// <param name="animationNumber">The animation number to play.</param>
        /// <returns>A Task representing the asynchronous operation.</returns>
        public async Task SendAnimationRequestAsync(byte rotation, byte animationNumber)
        {
            if (!_connectionManager.IsConnected)
            {
                _logger.LogError("🔒 No connection – cannot send animation request.");
                return; // Exit if not connected
            }
            _logger.LogInformation("🔄 Sending AnimationRequest packet (Rot: {Rot}, Anim: {Anim})...", rotation, animationNumber);
            try
            {
                // Use PacketBuilder to create and send the AnimationRequest packet
                await _connectionManager.Connection.SendAsync(() =>
                    PacketBuilder.BuildAnimationRequestPacket(_connectionManager.Connection.Output, rotation, animationNumber)
                );
                _logger.LogInformation("✔️ AnimationRequest packet sent.");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "💥 Error while sending AnimationRequest packet.");
            }
        }

        /// <summary>
        /// Sends a request to the server to initiate a walk action with a given path.
        /// </summary>
        /// <param name="startX">The starting X-coordinate of the walk.</param>
        /// <param name="startY">The starting Y-coordinate of the walk.</param>
        /// <param name="path">An array of bytes representing the path directions.</param>
        /// <returns>A Task representing the asynchronous operation.</returns>
        public async Task SendWalkRequestAsync(byte startX, byte startY, byte[] path)
        {
            if (!_connectionManager.IsConnected)
            {
                _logger.LogError("🔒 No connection – cannot send walk request.");
                return; // Exit if not connected
            }

            if (path == null || path.Length == 0)
            {
                _logger.LogWarning("🚶 Empty path – walk request not sent.");
                return; // Do not send walk request if path is empty
            }

            _logger.LogInformation("🚶 Sending WalkRequest packet with start ({StartX},{StartY}), {Steps} steps...", startX, startY, path.Length);
            try
            {
                // Use PacketBuilder to create and send the WalkRequest packet
                await _connectionManager.Connection.SendAsync(() =>
                    PacketBuilder.BuildWalkRequestPacket(_connectionManager.Connection.Output, startX, startY, path)
                );
                _logger.LogInformation("✔️ WalkRequest packet sent.");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "💥 Error while sending WalkRequest packet.");
            }
        }
    }
}