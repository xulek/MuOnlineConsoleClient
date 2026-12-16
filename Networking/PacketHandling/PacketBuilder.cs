using System.Buffers;
using System.Buffers.Binary;
using System.Text;
using MUnique.OpenMU.Network.Packets.ClientToServer;
using MUnique.OpenMU.Network.Packets.ConnectServer;
using MuOnlineConsole.Client; // For TargetProtocolVersion

namespace MuOnlineConsole.Networking.PacketHandling
{
    /// <summary>
    ///  Static class responsible for building outgoing network packets.
    ///  Provides methods to construct packets for various client-server communications, including login, character actions, and Connect Server requests.
    /// </summary>
    public static class PacketBuilder
    {
        // --- Game Server Packet Builders ---

        /// <summary>
        /// Builds a login packet with long password support.
        /// </summary>
        /// <param name="writer">The buffer writer to which the packet will be written.</param>
        /// <param name="username">The username for login.</param>
        /// <param name="password">The password for login.</param>
        /// <param name="clientVersion">Byte array representing the client version.</param>
        /// <param name="clientSerial">Byte array representing the client serial.</param>
        /// <param name="xor3Keys">XOR3 encryption keys for encrypting username and password.</param>
        /// <returns>The size of the built packet in bytes.</returns>
        public static int BuildLoginPacket(IBufferWriter<byte> writer, string username, string password, byte[] clientVersion, byte[] clientSerial, byte[] xor3Keys)
        {
            int packetLength = LoginLongPassword.Length; // Assuming long password format for broader compatibility
            var memory = writer.GetMemory(packetLength).Slice(0, packetLength);
            var loginPacket = new LoginLongPassword(memory); // Using ref struct for efficiency and to avoid allocations

            // Prepare spans for username and password to avoid heap allocations
            Span<byte> userBytes = stackalloc byte[loginPacket.Username.Length];
            Span<byte> passBytes = stackalloc byte[loginPacket.Password.Length];
            userBytes.Clear(); // Clear any potential garbage data
            passBytes.Clear(); // Clear any potential garbage data

            // Encode username and password into byte spans
            Encoding.ASCII.GetBytes(username, userBytes);
            Encoding.ASCII.GetBytes(password, passBytes);
            userBytes.CopyTo(loginPacket.Username); // Copy username bytes to packet buffer
            passBytes.CopyTo(loginPacket.Password); // Copy password bytes to packet buffer

            // Encrypt credentials using XOR3 *after* they are safely copied into the packet buffer
            EncryptXor3(loginPacket.Username, xor3Keys); // Encrypt username
            EncryptXor3(loginPacket.Password, xor3Keys); // Encrypt password

            loginPacket.TickCount = (uint)Environment.TickCount; // Set current tick count
            clientVersion.CopyTo(loginPacket.ClientVersion); // Copy client version
            clientSerial.CopyTo(loginPacket.ClientSerial); // Copy client serial

            // Struct constructor should handle setting packet header (Type, Code, Length, SubCode)
            return packetLength; // Return the length of the packet
        }

        /// <summary>
        /// Builds a packet to request the character list from the Game Server.
        /// </summary>
        /// <param name="writer">The buffer writer to which the packet will be written.</param>
        /// <returns>The size of the built packet in bytes.</returns>
        public static int BuildRequestCharacterListPacket(IBufferWriter<byte> writer)
        {
            int packetSize = RequestCharacterList.Length;
            var memory = writer.GetMemory(packetSize).Slice(0, packetSize);
            var packet = new RequestCharacterList(memory);
            packet.Language = 0; // Assuming English language or default language setting

            return packetSize; // Return the size of the packet
        }

        /// <summary>
        /// Builds a packet to select a character with the given name.
        /// </summary>
        /// <param name="writer">The buffer writer to which the packet will be written.</param>
        /// <param name="characterName">The name of the character to select.</param>
        /// <returns>The size of the built packet in bytes.</returns>
        public static int BuildSelectCharacterPacket(IBufferWriter<byte> writer, string characterName)
        {
            int packetSize = SelectCharacter.Length;
            var memory = writer.GetMemory(packetSize).Slice(0, packetSize);
            var packet = new SelectCharacter(memory);
            packet.Name = characterName; // Set the character name in the packet

            return packetSize; // Return the size of the packet
        }

        /// <summary>
        /// Builds a packet to request an instant move to the specified coordinates.
        /// </summary>
        /// <param name="writer">The buffer writer to which the packet will be written.</param>
        /// <param name="x">The target X-coordinate.</param>
        /// <param name="y">The target Y-coordinate.</param>
        /// <returns>The size of the built packet in bytes.</returns>
        public static int BuildInstantMoveRequestPacket(IBufferWriter<byte> writer, byte x, byte y)
        {
            int packetSize = InstantMoveRequest.Length;
            var memory = writer.GetMemory(packetSize).Slice(0, packetSize);
            var packet = new InstantMoveRequest(memory);
            packet.TargetX = x; // Set target X-coordinate
            packet.TargetY = y; // Set target Y-coordinate
            return packetSize; // Return the size of the packet
        }

        /// <summary>
        /// Builds a hit (melee attack) request packet targeting the specified object.
        /// </summary>
        /// <param name="writer">The buffer writer to which the packet will be written.</param>
        /// <param name="targetId">The target object id.</param>
        /// <param name="attackAnimation">The attack animation number.</param>
        /// <param name="direction">The looking direction (0=W .. 7=NW).</param>
        /// <returns>The size of the built packet in bytes.</returns>
        public static int BuildHitRequestPacket(IBufferWriter<byte> writer, ushort targetId, byte attackAnimation, byte direction)
        {
            int packetSize = HitRequest.Length;
            var memory = writer.GetMemory(packetSize).Slice(0, packetSize);
            var packet = new HitRequest(memory);
            packet.TargetId = targetId;
            packet.AttackAnimation = attackAnimation;
            packet.LookingDirection = direction;
            return packetSize;
        }

        /// <summary>
        /// Builds a targeted skill request packet.
        /// </summary>
        /// <param name="writer">The buffer writer to which the packet will be written.</param>
        /// <param name="skillId">The skill id to cast.</param>
        /// <param name="targetId">The target object id.</param>
        /// <returns>The size of the built packet in bytes.</returns>
        public static int BuildTargetedSkillPacket(IBufferWriter<byte> writer, ushort skillId, ushort targetId)
        {
            int packetSize = TargetedSkill.Length;
            var memory = writer.GetMemory(packetSize).Slice(0, packetSize);
            var packet = new TargetedSkill(memory);
            packet.SkillId = skillId;
            packet.TargetId = targetId;
            return packetSize;
        }

        /// <summary>
        /// Builds the ClientReadyAfterMapChange packet (C1 04 F3 12), required after a warp/map change.
        /// </summary>
        public static int BuildClientReadyAfterMapChangePacket(IBufferWriter<byte> writer)
        {
            const int packetSize = 4;
            var memory = writer.GetMemory(packetSize).Slice(0, packetSize);
            var span = memory.Span;
            span[0] = 0xC1;
            span[1] = 0x04;
            span[2] = 0xF3;
            span[3] = 0x12;
            return packetSize;
        }

        /// <summary>
        /// Builds a warp command request (C1 0A 8E 02) selecting an entry of the server warp list.
        /// </summary>
        public static int BuildWarpCommandPacket(IBufferWriter<byte> writer, ushort warpInfoIndex, uint commandKey = 0)
        {
            const int packetSize = 10;
            var memory = writer.GetMemory(packetSize).Slice(0, packetSize);
            var span = memory.Span;
            span[0] = 0xC1;
            span[1] = 0x0A;
            span[2] = 0x8E;
            span[3] = 0x02;
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(4, 4), commandKey);
            BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(8, 2), warpInfoIndex);
            return packetSize;
        }

        /// <summary>
        /// Builds an EnterGateRequest (C3 08 1C) with gate 0, used by the Wizard Teleport skill:
        /// bytes 4-5 = gate number (0), byte 6 = target X, byte 7 = target Y.
        /// </summary>
        public static int BuildEnterGateRequestPacket(IBufferWriter<byte> writer, ushort gateNumber, byte targetX, byte targetY)
        {
            const int packetSize = 8;
            var memory = writer.GetMemory(packetSize).Slice(0, packetSize);
            var span = memory.Span;
            span[0] = 0xC3;
            span[1] = 0x08;
            span[2] = 0x1C;
            span[3] = 0x00;
            BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(4, 2), gateNumber);
            span[6] = targetX;
            span[7] = targetY;
            return packetSize;
        }

        /// <summary>
        /// Builds an area skill request packet (used by skills like Evil Spirit, Hellfire, Flame, etc.).
        /// </summary>
        public static int BuildAreaSkillPacket(IBufferWriter<byte> writer, ushort skillId, byte targetX, byte targetY, byte rotation, ushort extraTargetId, byte animationCounter = 0)
        {
            int packetSize = AreaSkill.Length;
            var memory = writer.GetMemory(packetSize).Slice(0, packetSize);
            var packet = new AreaSkill(memory);
            packet.SkillId = skillId;
            packet.TargetX = targetX;
            packet.TargetY = targetY;
            packet.Rotation = rotation;
            packet.ExtraTargetId = extraTargetId;
            packet.AnimationCounter = animationCounter;
            return packetSize;
        }

        /// <summary>
        /// Builds a GuildKickPlayerRequest (C1 53) used both for leaving your own guild (playerName = own name)
        /// and for guild masters to kick someone. SecurityCode is read from offset 13.
        /// </summary>
        public static int BuildGuildKickPlayerRequestPacket(IBufferWriter<byte> writer, string playerName, string securityCode)
        {
            byte[] nameBytes = Encoding.UTF8.GetBytes(playerName ?? string.Empty);
            byte[] codeBytes = Encoding.UTF8.GetBytes(securityCode ?? string.Empty);
            int packetSize = 13 + codeBytes.Length + 1;
            var memory = writer.GetMemory(packetSize).Slice(0, packetSize);
            var span = memory.Span;
            span.Clear();
            span[0] = 0xC1;
            span[1] = (byte)packetSize;
            span[2] = 0x53;
            nameBytes.AsSpan(0, Math.Min(10, nameBytes.Length)).CopyTo(span.Slice(3, 10));
            codeBytes.CopyTo(span.Slice(13));
            span[13 + codeBytes.Length] = 0x00;
            return packetSize;
        }

        /// <summary>
        /// Builds a talk-to-NPC request packet.
        /// </summary>
        public static int BuildTalkToNpcPacket(IBufferWriter<byte> writer, ushort npcId)
        {
            const int length = 5;
            var memory = writer.GetMemory(length).Slice(0, length);
            var span = memory.Span;
            span[0] = 0xC3;
            span[1] = 0x05;
            span[2] = 0x30;
            span[3] = (byte)(npcId >> 8);
            span[4] = (byte)(npcId & 0xFF);
            return length;
        }

        /// <summary>
        /// Builds a public chat message packet.
        /// </summary>
        public static int BuildPublicChatPacket(IBufferWriter<byte> writer, string characterName, string message)
        {
            byte[] nameBytes = Encoding.ASCII.GetBytes(characterName ?? string.Empty);
            byte[] messageBytes = Encoding.ASCII.GetBytes(message ?? string.Empty);
            int length = 3 + 10 + messageBytes.Length + 1;

            var memory = writer.GetMemory(length).Slice(0, length);
            var span = memory.Span;
            span[0] = 0xC1;
            span[1] = (byte)length;
            span[2] = 0x00;
            span.Slice(3, 10).Clear();
            nameBytes.AsSpan(0, Math.Min(10, nameBytes.Length)).CopyTo(span.Slice(3, 10));
            messageBytes.CopyTo(span.Slice(13));
            span[13 + messageBytes.Length] = 0x00;

            return length;
        }

        /// <summary>
        /// Builds a whisper (private chat) message packet.
        /// </summary>
        public static int BuildWhisperPacket(IBufferWriter<byte> writer, string receiverName, string message)
        {
            byte[] nameBytes = Encoding.ASCII.GetBytes(receiverName ?? string.Empty);
            byte[] messageBytes = Encoding.ASCII.GetBytes(message ?? string.Empty);
            int length = 3 + 10 + messageBytes.Length + 1;

            var memory = writer.GetMemory(length).Slice(0, length);
            var span = memory.Span;
            span[0] = 0xC1;
            span[1] = (byte)length;
            span[2] = 0x02;
            span.Slice(3, 10).Clear();
            nameBytes.AsSpan(0, Math.Min(10, nameBytes.Length)).CopyTo(span.Slice(3, 10));
            messageBytes.CopyTo(span.Slice(13));
            span[13 + messageBytes.Length] = 0x00;

            return length;
        }

        /// <summary>
        /// Builds a walk request packet with a sequence of directions.
        /// </summary>
        /// <param name="writer">The buffer writer to which the packet will be written.</param>
        /// <param name="startX">The starting X-coordinate of the walk.</param>
        /// <param name="startY">The starting Y-coordinate of the walk.</param>
        /// <param name="path">An array of bytes representing the path directions.</param>
        /// <returns>The size of the built packet in bytes, or 0 if the path is null or empty.</returns>
        public static int BuildWalkRequestPacket(IBufferWriter<byte> writer, byte startX, byte startY, byte[] path)
        {
            if (path == null || path.Length == 0) return 0; // Return 0 if no path is provided

            // Calculate the number of bytes needed to pack direction steps (2 steps per byte)
            int stepsDataLength = (path.Length + 1) / 2;
            int packetSize = WalkRequest.GetRequiredSize(stepsDataLength); // Get size based on path length

            var memory = writer.GetMemory(packetSize).Slice(0, packetSize);
            var packet = new WalkRequest(memory);

            packet.SourceX = startX; // Set starting X-coordinate
            packet.SourceY = startY; // Set starting Y-coordinate
            packet.StepCount = (byte)path.Length; // Set total steps in the path
            // Set initial rotation/direction based on the first step (if path is not empty)
            packet.TargetRotation = (path.Length > 0) ? path[0] : (byte)0;

            var directionsSpan = packet.Directions; // Span to write direction bytes into
            int pathIndex = 0;
            for (int i = 0; i < stepsDataLength; i++)
            {
                // Get the high nibble (first direction step for this byte)
                byte highNibble = (pathIndex < path.Length) ? path[pathIndex++] : (byte)0x0F; // Use 0x0F for padding if path ends

                // Get the low nibble (second direction step for this byte)
                byte lowNibble = (pathIndex < path.Length) ? path[pathIndex++] : (byte)0x0F; // Use 0x0F for padding if path ends

                // Combine two 4-bit direction steps into one byte
                directionsSpan[i] = (byte)((highNibble << 4) | (lowNibble & 0x0F));
            }
            return packetSize; // Return the size of the packet
        }

        /// <summary>
        /// Builds a packet to request picking up an item from the ground.
        /// </summary>
        /// <param name="writer">The buffer writer to which the packet will be written.</param>
        /// <param name="itemId">The ID of the item to pick up.</param>
        /// <param name="version">The target protocol version to determine the correct packet structure.</param>
        /// <returns>The size of the built packet in bytes.</returns>
        public static int BuildPickupItemRequestPacket(IBufferWriter<byte> writer, ushort itemId, TargetProtocolVersion version)
        {
            // Choose packet structure based on protocol version (different packet codes and structures in 0.75 vs later versions)
            if (version == TargetProtocolVersion.Version097 || version == TargetProtocolVersion.Season6) // C3 22 is used from 0.97 onwards
            {
                int packetSize = PickupItemRequest.Length;
                var memory = writer.GetMemory(packetSize).Slice(0, packetSize);
                var packet = new PickupItemRequest(memory);
                packet.ItemId = itemId; // Set item ID (BigEndian for 0.97+)
                return packetSize; // Return the size of the packet
            }
            else // Version075 uses C1 22
            {
                int packetSize = PickupItemRequest075.Length;
                var memory = writer.GetMemory(packetSize).Slice(0, packetSize);
                var packet = new PickupItemRequest075(memory);
                packet.ItemId = itemId; // Set item ID (BigEndian for 0.75)
                return packetSize; // Return the size of the packet
            }
        }

        /// <summary>
        /// Builds a packet to request animation (e.g., character rotation or action animation).
        /// </summary>
        /// <param name="writer">The buffer writer to which the packet will be written.</param>
        /// <param name="rotation">The rotation direction.</param>
        /// <param name="animationNumber">The animation number to play.</param>
        /// <returns>The size of the built packet in bytes.</returns>
        public static int BuildAnimationRequestPacket(IBufferWriter<byte> writer, byte rotation, byte animationNumber)
        {
            int packetSize = AnimationRequest.Length;
            var memory = writer.GetMemory(packetSize).Slice(0, packetSize);
            var packet = new AnimationRequest(memory);
            packet.Rotation = rotation; // Set rotation direction
            packet.AnimationNumber = animationNumber; // Set animation number
            return packetSize; // Return the size of the packet
        }

        /// <summary>
        /// Builds an item move request (C3 24). Used to move items between storages,
        /// including equipping/unequipping items (Inventory &lt;-&gt; equipment slots).
        /// </summary>
        public static int BuildItemMoveRequestPacket(IBufferWriter<byte> writer, byte fromStorage, byte fromSlot, ReadOnlySpan<byte> itemData, byte toStorage, byte toSlot)
        {
            const int length = 19;
            var memory = writer.GetMemory(length).Slice(0, length);
            var span = memory.Span;
            span[0] = 0xC3;
            span[1] = length;
            span[2] = 0x24;
            span[3] = fromStorage;
            span[4] = fromSlot;
            span.Slice(5, 12).Clear();
            itemData.Slice(0, Math.Min(12, itemData.Length)).CopyTo(span.Slice(5, 12));
            span[17] = toStorage;
            span[18] = toSlot;
            return length;
        }

        /// <summary>
        /// Builds an inventory item equip request (C1 BF 20).
        /// </summary>
        public static int BuildInventoryItemEquipRequestPacket(IBufferWriter<byte> writer, byte inventorySlot, byte value)
        {
            const int length = 6;
            var memory = writer.GetMemory(length).Slice(0, length);
            var span = memory.Span;
            span[0] = 0xC1;
            span[1] = length;
            span[2] = 0xBF;
            span[3] = 0x20;
            span[4] = inventorySlot;
            span[5] = value;
            return length;
        }

        /// <summary>
        /// Builds a consume item request (C3 26), e.g. to drink a potion.
        /// </summary>
        public static int BuildConsumeItemRequestPacket(IBufferWriter<byte> writer, byte itemSlot, byte targetSlot = 0xFF, byte fruitUsage = 0)
        {
            const int length = 6;
            var memory = writer.GetMemory(length).Slice(0, length);
            var span = memory.Span;
            span[0] = 0xC3;
            span[1] = length;
            span[2] = 0x26;
            span[3] = itemSlot;
            span[4] = targetSlot;
            span[5] = fruitUsage;
            return length;
        }

        /// <summary>
        /// Builds a party invite response (C1 41).
        /// </summary>
        public static int BuildPartyInviteResponsePacket(IBufferWriter<byte> writer, bool accepted, ushort requesterId)
        {
            const int length = 6;
            var memory = writer.GetMemory(length).Slice(0, length);
            var span = memory.Span;
            span[0] = 0xC1;
            span[1] = length;
            span[2] = 0x41;
            span[3] = accepted ? (byte)1 : (byte)0;
            span[4] = (byte)(requesterId >> 8);
            span[5] = (byte)(requesterId & 0xFF);
            return length;
        }

        /// <summary>
        /// Builds a party invite request (C1 05 40 + target player id).
        /// </summary>
        public static int BuildPartyInviteRequestPacket(IBufferWriter<byte> writer, ushort playerId)
        {
            const int length = 5;
            var memory = writer.GetMemory(length).Slice(0, length);
            var span = memory.Span;
            span[0] = 0xC1;
            span[1] = length;
            span[2] = 0x40;
            span[3] = (byte)(playerId >> 8);
            span[4] = (byte)(playerId & 0xFF);
            return length;
        }

        /// <summary>
        /// Builds a party list request (C1 42 00).
        /// </summary>
        public static int BuildPartyListRequestPacket(IBufferWriter<byte> writer)
        {
            const int length = 4;
            var memory = writer.GetMemory(length).Slice(0, length);
            var span = memory.Span;
            span[0] = 0xC1;
            span[1] = length;
            span[2] = 0x42;
            span[3] = 0x00;
            return length;
        }

        /// <summary>
        /// Builds a legacy quest state list request (C1 03 A0).
        /// </summary>
        public static int BuildLegacyQuestStateRequestPacket(IBufferWriter<byte> writer)
        {
            const int length = 3;
            var memory = writer.GetMemory(length).Slice(0, length);
            var span = memory.Span;
            span[0] = 0xC1;
            span[1] = length;
            span[2] = 0xA0;
            return length;
        }

        /// <summary>
        /// Builds a legacy quest state set request (C1 05 A2 &lt;quest&gt; &lt;state&gt;).
        /// </summary>
        public static int BuildLegacyQuestStateSetRequestPacket(IBufferWriter<byte> writer, byte questNumber, byte newState)
        {
            const int length = 5;
            var memory = writer.GetMemory(length).Slice(0, length);
            var span = memory.Span;
            span[0] = 0xC1;
            span[1] = length;
            span[2] = 0xA2;
            span[3] = questNumber;
            span[4] = newState;
            return length;
        }

        /// <summary>
        /// Builds an NPC action request (C1 04 D0 &lt;subcode&gt;), e.g. EnterOnWerewolf (7) or EnterOnGatekeeper (8).
        /// </summary>
        public static int BuildNpcActionRequestPacket(IBufferWriter<byte> writer, byte subCode)
        {
            const int length = 4;
            var memory = writer.GetMemory(length).Slice(0, length);
            var span = memory.Span;
            span[0] = 0xC1;
            span[1] = length;
            span[2] = 0xD0;
            span[3] = subCode;
            return length;
        }

        /// <summary>
        /// Builds a drop item request (C3 23).
        /// </summary>
        public static int BuildDropItemRequestPacket(IBufferWriter<byte> writer, byte x, byte y, byte itemSlot)
        {
            const int length = 6;
            var memory = writer.GetMemory(length).Slice(0, length);
            var span = memory.Span;
            span[0] = 0xC3;
            span[1] = length;
            span[2] = 0x23;
            span[3] = x;
            span[4] = y;
            span[5] = itemSlot;
            return length;
        }

        /// <summary>
        /// Builds a respawn request after death (C3 04 05 00).
        /// </summary>
        public static int BuildRespawnRequestPacket(IBufferWriter<byte> writer)
        {
            const int length = 4;
            var memory = writer.GetMemory(length).Slice(0, length);
            var span = memory.Span;
            span[0] = 0xC3;
            span[1] = length;
            span[2] = 0x05;
            span[3] = 0x00;
            return length;
        }

        /// <summary>
        /// Builds an inventory request (C3 F3 10) to re-sync the inventory.
        /// </summary>
        public static int BuildInventoryRequestPacket(IBufferWriter<byte> writer)
        {
            const int length = 4;
            var memory = writer.GetMemory(length).Slice(0, length);
            var span = memory.Span;
            span[0] = 0xC3;
            span[1] = length;
            span[2] = 0xF3;
            span[3] = 0x10;
            return length;
        }

        /// <summary>
        /// Builds a buy-from-NPC request (C3 32).
        /// </summary>
        public static int BuildBuyItemFromNpcRequestPacket(IBufferWriter<byte> writer, byte npcItemSlot)
        {
            const int length = 4;
            var memory = writer.GetMemory(length).Slice(0, length);
            var span = memory.Span;
            span[0] = 0xC3;
            span[1] = length;
            span[2] = 0x32;
            span[3] = npcItemSlot;
            return length;
        }

        /// <summary>
        /// Builds a sell-to-NPC request (C3 33).
        /// </summary>
        public static int BuildSellItemToNpcRequestPacket(IBufferWriter<byte> writer, byte inventorySlot)
        {
            const int length = 4;
            var memory = writer.GetMemory(length).Slice(0, length);
            var span = memory.Span;
            span[0] = 0xC3;
            span[1] = length;
            span[2] = 0x33;
            span[3] = inventorySlot;
            return length;
        }

        /// <summary>
        /// Builds a "close NPC dialog" request (C1 03 31).
        /// </summary>
        public static int BuildCloseNpcDialogPacket(IBufferWriter<byte> writer)
        {
            const int length = 3;
            var memory = writer.GetMemory(length).Slice(0, length);
            var span = memory.Span;
            span[0] = 0xC1;
            span[1] = length;
            span[2] = 0x31;
            return length;
        }

        /// <summary>
        /// Builds a warehouse (vault) open request. Season 6 uses C3 03 81.
        /// </summary>
        public static int BuildWarehouseRequestPacket(IBufferWriter<byte> writer)
        {
            const int length = 3;
            var memory = writer.GetMemory(length).Slice(0, length);
            var span = memory.Span;
            span[0] = 0xC3;
            span[1] = length;
            span[2] = 0x81;
            return length;
        }

        /// <summary>
        /// Builds a "store item into the warehouse" request (C3 04 82 + inventory slot).
        /// </summary>
        public static int BuildWarehouseStoreItemPacket(IBufferWriter<byte> writer, byte inventorySlot)
        {
            const int length = 4;
            var memory = writer.GetMemory(length).Slice(0, length);
            var span = memory.Span;
            span[0] = 0xC3;
            span[1] = length;
            span[2] = 0x82;
            span[3] = inventorySlot;
            return length;
        }

        /// <summary>
        /// Builds a "take item out of the warehouse" request (C3 04 83 + warehouse slot).
        /// </summary>
        public static int BuildWarehouseGetItemPacket(IBufferWriter<byte> writer, byte warehouseSlot)
        {
            const int length = 4;
            var memory = writer.GetMemory(length).Slice(0, length);
            var span = memory.Span;
            span[0] = 0xC3;
            span[1] = length;
            span[2] = 0x83;
            span[3] = warehouseSlot;
            return length;
        }

        /// <summary>
        /// Builds a chaos machine mix request (C3 04 86 + mix type). The items must already be
        /// placed in the chaos machine dialog slots.
        /// </summary>
        public static int BuildChaosMachineMixRequest(IBufferWriter<byte> writer, byte mixType)
        {
            const int length = 4;
            var memory = writer.GetMemory(length).Slice(0, length);
            var span = memory.Span;
            span[0] = 0xC3;
            span[1] = length;
            span[2] = 0x86;
            span[3] = mixType;
            return length;
        }

        /// <summary>
        /// Builds a close-crafting-dialog request (C3 03 87).
        /// </summary>
        public static int BuildCloseCraftingDialogPacket(IBufferWriter<byte> writer)
        {
            const int length = 3;
            var memory = writer.GetMemory(length).Slice(0, length);
            var span = memory.Span;
            span[0] = 0xC3;
            span[1] = length;
            span[2] = 0x87;
            return length;
        }

        /// <summary>
        /// Builds a Lahap jewel mix/unmix request (C3 07 BC). ItemType values follow the
        /// classic client table (0 = Bless, 1 = Soul, 2 = Life, 3 = Creation, 4 = Guardian,
        /// 5 = Harmony, 6 = Chaos).
        /// </summary>
        public static int BuildLahapJewelMixRequest(IBufferWriter<byte> writer, byte operation, byte itemType, byte stackSize, byte sourceSlot)
        {
            const int length = 7;
            var memory = writer.GetMemory(length).Slice(0, length);
            var span = memory.Span;
            span[0] = 0xC3;
            span[1] = length;
            span[2] = 0xBC;
            span[3] = operation;
            span[4] = itemType;
            span[5] = stackSize;
            span[6] = sourceSlot;
            return length;
        }

        /// <summary>
        /// Builds a trade request (C3 36) for the given player id.
        /// </summary>
        public static int BuildTradeRequestPacket(IBufferWriter<byte> writer, ushort playerId)
        {
            const int length = 5;
            var memory = writer.GetMemory(length).Slice(0, length);
            var span = memory.Span;
            span[0] = 0xC3;
            span[1] = length;
            span[2] = 0x36;
            span[3] = (byte)(playerId >> 8);
            span[4] = (byte)(playerId & 0xFF);
            return length;
        }

        /// <summary>
        /// Builds a trade request response (C1 37).
        /// </summary>
        public static int BuildTradeRequestResponsePacket(IBufferWriter<byte> writer, bool accepted)
        {
            const int length = 4;
            var memory = writer.GetMemory(length).Slice(0, length);
            var span = memory.Span;
            span[0] = 0xC1;
            span[1] = length;
            span[2] = 0x37;
            span[3] = accepted ? (byte)1 : (byte)0;
            return length;
        }

        /// <summary>
        /// Builds a set-trade-money request (C1 3A).
        /// </summary>
        public static int BuildSetTradeMoneyPacket(IBufferWriter<byte> writer, uint amount)
        {
            const int length = 8;
            var memory = writer.GetMemory(length).Slice(0, length);
            var span = memory.Span;
            span[0] = 0xC1;
            span[1] = length;
            span[2] = 0x3A;
            span[3] = 0x00;
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(4, 4), amount);
            return length;
        }

        /// <summary>
        /// Builds a trade button state change request (C1 3C). 1 = checked (accept), 0 = unchecked.
        /// </summary>
        public static int BuildTradeButtonStatePacket(IBufferWriter<byte> writer, byte state)
        {
            const int length = 4;
            var memory = writer.GetMemory(length).Slice(0, length);
            var span = memory.Span;
            span[0] = 0xC1;
            span[1] = length;
            span[2] = 0x3C;
            span[3] = state;
            return length;
        }

        /// <summary>
        /// Builds a trade cancel request (C1 3D).
        /// </summary>
        public static int BuildTradeCancelPacket(IBufferWriter<byte> writer)
        {
            const int length = 4;
            var memory = writer.GetMemory(length).Slice(0, length);
            var span = memory.Span;
            span[0] = 0xC1;
            span[1] = length;
            span[2] = 0x3D;
            span[3] = 0x00;
            return length;
        }

        // --- Connect Server Packet Builders ---

        /// <summary>
        /// Builds a packet to request the list of game servers from the Connect Server.
        /// </summary>
        /// <param name="writer">The buffer writer to which the packet will be written.</param>
        /// <returns>The size of the built packet in bytes.</returns>
        public static int BuildServerListRequestPacket(IBufferWriter<byte> writer)
        {
            int packetSize = ServerListRequest.Length;
            var memory = writer.GetMemory(packetSize).Slice(0, packetSize);
            _ = new ServerListRequest(memory); // Initialize packet header and structure
            return packetSize; // Return the size of the packet
        }

        /// <summary>
        /// Builds a packet to request connection information for a specific game server from the Connect Server.
        /// </summary>
        /// <param name="writer">The buffer writer to which the packet will be written.</param>
        /// <param name="serverId">The ID of the server for which to request connection info.</param>
        /// <returns>The size of the built packet in bytes.</returns>
        public static int BuildServerInfoRequestPacket(IBufferWriter<byte> writer, ushort serverId)
        {
            int packetSize = ConnectionInfoRequest.Length;
            var memory = writer.GetMemory(packetSize).Slice(0, packetSize);
            var packet = new ConnectionInfoRequest(memory);
            packet.ServerId = serverId; // Set the server ID for the connection info request
            return packetSize; // Return the size of the packet
        }


        // --- Helper Methods ---

        /// <summary>
        ///  Encrypts a span of bytes using XOR3 encryption with the provided keys.
        ///  This method modifies the input span directly, applying the XOR3 encryption in-place.
        /// </summary>
        /// <param name="data">The span of bytes to encrypt.</param>
        /// <param name="xor3Keys">The XOR3 encryption keys (3 bytes).</param>
        private static void EncryptXor3(Span<byte> data, byte[] xor3Keys)
        {
            for (int i = 0; i < data.Length; i++)
            {
                data[i] ^= xor3Keys[i % 3]; // Apply XOR with key, cycling through the 3 keys
            }
        }
    }
}