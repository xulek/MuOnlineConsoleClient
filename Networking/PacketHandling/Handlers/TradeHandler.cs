using System.Text;
using Microsoft.Extensions.Logging;
using MuOnlineConsole.Client; // For CharacterState, SimpleLoginClient
using MuOnlineConsole.Core.Utilities; // For PacketHandlerAttribute
using MuOnlineConsole.Networking.Services; // For CharacterService

namespace MuOnlineConsole.Networking.PacketHandling.Handlers
{
    /// <summary>
    /// Handles player-to-player trade packets (0x36..0x3D).
    /// </summary>
    public class TradeHandler : IGamePacketHandler
    {
        private readonly ILogger<TradeHandler> _logger;
        private readonly CharacterState _characterState;
        private readonly SimpleLoginClient _client;
        private readonly CharacterService _characterService;

        public TradeHandler(ILoggerFactory loggerFactory, CharacterState characterState, SimpleLoginClient client, CharacterService characterService)
        {
            _logger = loggerFactory.CreateLogger<TradeHandler>();
            _characterState = characterState;
            _client = client;
            _characterService = characterService;
        }

        [PacketHandler(0x36, PacketRouter.NoSubCode)] // Incoming trade request
        public Task HandleIncomingTradeRequestAsync(Memory<byte> packet)
        {
            try
            {
                string name = ReadFixedString(packet.Span, 3, Math.Min(10, packet.Length - 3));
                _characterState.TradeActive = true;
                _characterState.TradePartner = name;
                _logger.LogInformation("🤝 Incoming trade request from '{Name}'.", name);
                _client.ViewModel.AddLogMessage($"🤝 Trade request from {name}.", LogLevel.Information);

                if (_client.TradeAutoAccept)
                {
                    _ = _characterService.SendTradeResponseAsync(true);
                    _client.ViewModel.AddLogMessage("🤝 Trade auto-accepted.", LogLevel.Information);
                }
            }
            catch (Exception ex) { _logger.LogError(ex, "💥 Error parsing incoming trade request."); }
            return Task.CompletedTask;
        }

        [PacketHandler(0x37, PacketRouter.NoSubCode)] // TradeRequestAnswer
        public Task HandleTradeRequestAnswerAsync(Memory<byte> packet)
        {
            try
            {
                bool accepted = packet.Length > 3 && packet.Span[3] != 0;
                string name = packet.Length > 4 ? ReadFixedString(packet.Span, 4, Math.Min(10, packet.Length - 4)) : "?";
                if (accepted)
                {
                    _characterState.TradeActive = true;
                    _characterState.TradePartner = name;
                    _logger.LogInformation("🤝 Trade accepted by '{Name}'. Trade window open.", name);
                    _client.ViewModel.AddLogMessage($"🤝 Trade with {name} accepted.", LogLevel.Information);
                }
                else
                {
                    _logger.LogInformation("🤝 Trade with '{Name}' was declined.", name);
                    _client.ViewModel.AddLogMessage($"🤝 {name} declined the trade.", LogLevel.Warning);
                }
            }
            catch (Exception ex) { _logger.LogError(ex, "💥 Error parsing TradeRequestAnswer."); }
            return Task.CompletedTask;
        }

        [PacketHandler(0x38, PacketRouter.NoSubCode)] // TradeItemRemoved
        public Task HandleTradeItemRemovedAsync(Memory<byte> packet)
        {
            try
            {
                if (packet.Length < 4) return Task.CompletedTask;
                byte slot = packet.Span[3];
                _characterState.RemoveTradeItem(slot);
                _logger.LogInformation("🤝 Partner removed item from trade slot {Slot}.", slot);
            }
            catch (Exception ex) { _logger.LogError(ex, "💥 Error parsing TradeItemRemoved."); }
            return Task.CompletedTask;
        }

        [PacketHandler(0x39, PacketRouter.NoSubCode)] // TradeItemAdded
        public Task HandleTradeItemAddedAsync(Memory<byte> packet)
        {
            try
            {
                if (packet.Length < 5) return Task.CompletedTask;
                byte slot = packet.Span[3];
                var itemData = packet.Slice(4).ToArray();
                _characterState.AddOrUpdateTradeItem(slot, itemData);
                string itemName = ItemDatabase.GetItemName(itemData) ?? "Unknown item";
                _logger.LogInformation("🤝 Partner added '{Item}' to trade slot {Slot}.", itemName, slot);
                _client.ViewModel.AddLogMessage($"🤝 Trade: partner added {itemName} (slot {slot}).", LogLevel.Information);
            }
            catch (Exception ex) { _logger.LogError(ex, "💥 Error parsing TradeItemAdded."); }
            return Task.CompletedTask;
        }

        [PacketHandler(0x3B, PacketRouter.NoSubCode)] // TradeMoneyUpdate
        public Task HandleTradeMoneyUpdateAsync(Memory<byte> packet)
        {
            try
            {
                if (packet.Length < 8) return Task.CompletedTask;
                uint amount = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(packet.Span.Slice(4, 4));
                _characterState.TradePartnerMoney = amount;
                _logger.LogInformation("💰 Partner set trade money to {Amount:N0} zen.", amount);
                _client.ViewModel.AddLogMessage($"💰 Trade: partner offers {amount:N0} zen.", LogLevel.Information);
            }
            catch (Exception ex) { _logger.LogError(ex, "💥 Error parsing TradeMoneyUpdate."); }
            return Task.CompletedTask;
        }

        [PacketHandler(0x3C, PacketRouter.NoSubCode)] // TradeButtonStateChanged
        public Task HandleTradeButtonStateChangedAsync(Memory<byte> packet)
        {
            try
            {
                if (packet.Length < 4) return Task.CompletedTask;
                byte state = packet.Span[3];
                _logger.LogInformation("🤝 Partner trade button state: {State}.", state);
            }
            catch (Exception ex) { _logger.LogError(ex, "💥 Error parsing TradeButtonStateChanged."); }
            return Task.CompletedTask;
        }

        [PacketHandler(0x3D, PacketRouter.NoSubCode)] // TradeFinished
        public Task HandleTradeFinishedAsync(Memory<byte> packet)
        {
            try
            {
                byte result = packet.Length > 3 ? packet.Span[3] : (byte)0;
                string text = result switch
                {
                    0 => "cancelled",
                    1 => "completed successfully",
                    2 => "failed: inventory full",
                    3 => "failed: timed out",
                    4 => "failed: item not tradable",
                    _ => $"finished (code {result})"
                };
                _logger.LogInformation("🤝 Trade {Result}.", text);
                _client.ViewModel.AddLogMessage($"🤝 Trade {text}.", result == 1 ? LogLevel.Information : LogLevel.Warning);
                _characterState.ClearTrade();
            }
            catch (Exception ex) { _logger.LogError(ex, "💥 Error parsing TradeFinished."); }
            return Task.CompletedTask;
        }

        private static string ReadFixedString(ReadOnlySpan<byte> span, int offset, int length)
        {
            if (length <= 0) return string.Empty;
            var slice = span.Slice(offset, length);
            int end = slice.IndexOf((byte)0);
            if (end >= 0) slice = slice.Slice(0, end);
            return Encoding.ASCII.GetString(slice).Trim();
        }
    }
}
