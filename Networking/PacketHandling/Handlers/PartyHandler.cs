using System.Text;
using Microsoft.Extensions.Logging;
using MuOnlineConsole.Client; // For CharacterState, SimpleLoginClient
using MuOnlineConsole.Core.Utilities; // For PacketHandlerAttribute
using MuOnlineConsole.Networking.Services; // For CharacterService

namespace MuOnlineConsole.Networking.PacketHandling.Handlers
{
    /// <summary>
    /// Handles party packets: invites, party list and health updates.
    /// </summary>
    public class PartyHandler : IGamePacketHandler
    {
        private readonly ILogger<PartyHandler> _logger;
        private readonly CharacterState _characterState;
        private readonly SimpleLoginClient _client;
        private readonly CharacterService _characterService;

        public PartyHandler(ILoggerFactory loggerFactory, CharacterState characterState, SimpleLoginClient client, CharacterService characterService)
        {
            _logger = loggerFactory.CreateLogger<PartyHandler>();
            _characterState = characterState;
            _client = client;
            _characterService = characterService;
        }

        [PacketHandler(0x40, PacketRouter.NoSubCode)] // PartyRequest (incoming invite)
        public Task HandlePartyRequestAsync(Memory<byte> packet)
        {
            try
            {
                if (packet.Length < 5) return Task.CompletedTask;
                ushort requesterId = (ushort)((packet.Span[3] << 8) | packet.Span[4]);
                string? requesterName = _client.GetPlayerNameById(requesterId);
                _logger.LogInformation("👥 Party invite from player id {Id} ({Name}).", requesterId, requesterName ?? "unknown");
                _client.ViewModel.AddLogMessage($"👥 Party invite from id {requesterId} ({requesterName ?? "unknown"}).", LogLevel.Information);
                if (_client.ShouldAutoAcceptParty(requesterId))
                {
                    _ = _characterService.SendPartyInviteResponseAsync(true, requesterId);
                    _logger.LogInformation("👥 Party invite from {Name} auto-accepted.", requesterName ?? requesterId.ToString());
                    _client.ViewModel.AddLogMessage($"👥 Party invite from {requesterName ?? requesterId.ToString()} auto-accepted.", LogLevel.Information);
                }
                else
                {
                    _logger.LogInformation("👥 Party invite from {Name} ignored by auto-accept rules.", requesterName ?? requesterId.ToString());
                }
            }
            catch (Exception ex) { _logger.LogError(ex, "💥 Error parsing PartyRequest."); }
            return Task.CompletedTask;
        }

        [PacketHandler(0x41, PacketRouter.NoSubCode)] // PartyRequestResult
        public Task HandlePartyRequestResultAsync(Memory<byte> packet)
        {
            if (packet.Length >= 4)
            {
                _logger.LogInformation("👥 Party request result: {Result}.", packet.Span[3]);
            }
            return Task.CompletedTask;
        }

        [PacketHandler(0x42, PacketRouter.NoSubCode)] // PartyList (C1 42 01)
        public Task HandlePartyListAsync(Memory<byte> packet)
        {
            try
            {
                if (packet.Length < 5) return Task.CompletedTask;
                if (packet.Span[3] != 0x01) return Task.CompletedTask; // Only the S6 party list sub-code

                byte count = packet.Span[4];
                const int memberSize = 24;
                var members = new List<CharacterState.PartyMemberInfo>();
                int offset = 5;

                for (int i = 0; i < count && offset + memberSize <= packet.Length; i++)
                {
                    string name = ReadFixedString(packet.Span, offset, 10);
                    byte index = packet.Span[offset + 10];
                    byte mapId = packet.Span[offset + 11];
                    byte x = packet.Span[offset + 12];
                    byte y = packet.Span[offset + 13];
                    uint hp = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(packet.Span.Slice(offset + 16, 4));
                    uint maxHp = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(packet.Span.Slice(offset + 20, 4));
                    members.Add(new CharacterState.PartyMemberInfo
                    {
                        Name = name,
                        Index = index,
                        MapId = mapId,
                        X = x,
                        Y = y,
                        Health = hp,
                        MaximumHealth = maxHp
                    });
                    offset += memberSize;
                }

                _characterState.SetPartyMembers(members);
                _logger.LogInformation("👥 Party list: {Count} member(s).", members.Count);
                foreach (var m in members)
                {
                    _logger.LogInformation("PARTY name='{Name}' idx={Index} map={Map} pos=({X},{Y}) hp={Hp}/{MaxHp}",
                        m.Name, m.Index, m.MapId, m.X, m.Y, m.Health, m.MaximumHealth);
                }

                _client.ViewModel.SyncPartyMarkers(members);
            }
            catch (Exception ex) { _logger.LogError(ex, "💥 Error parsing PartyList."); }
            return Task.CompletedTask;
        }

        [PacketHandler(0x44, PacketRouter.NoSubCode)] // PartyHealthUpdate
        public Task HandlePartyHealthUpdateAsync(Memory<byte> packet)
        {
            // Health-only updates don't carry positions; nothing to do for the map.
            return Task.CompletedTask;
        }

        private static string ReadFixedString(ReadOnlySpan<byte> span, int offset, int length)
        {
            var slice = span.Slice(offset, length);
            int end = slice.IndexOf((byte)0);
            if (end >= 0) slice = slice.Slice(0, end);
            return Encoding.ASCII.GetString(slice).Trim();
        }
    }
}
