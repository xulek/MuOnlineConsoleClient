namespace MuOnlineConsole.Core.Utilities
{
    /// <summary>
    /// Season 6 skill catalogue (ids match the OpenMU/classic skill table). Used for the skill
    /// selector and for readable names in the combat panel.
    /// </summary>
    public static class SkillDatabase
    {
        public sealed record SkillInfo(string Name, int Mana, string Class);

        private static readonly Dictionary<ushort, SkillInfo> Skills = new()
        {
            [1] = new("Poison", 15, "Elf"),
            [2] = new("Meteorito", 30, "Wizard"),
            [3] = new("Relámpago", 20, "Wizard"),
            [4] = new("Bola de Fuego", 10, "Wizard"),
            [5] = new("Llama", 25, "Wizard"),
            [6] = new("Teleport", 50, "Wizard"),
            [7] = new("Hielo", 15, "Wizard"),
            [8] = new("Remolino", 40, "Elf"),
            [9] = new("Espíritu Maligno", 20, "Dark Lord"),
            [10] = new("Infierno", 70, "Wizard"),
            [11] = new("Onda de Poder", 15, "Wizard"),
            [12] = new("Rayo de Agua", 25, "Wizard"),
            [13] = new("Cometfall", 80, "Wizard"),
            [14] = new("Inferno+", 90, "Wizard"),
            [15] = new("Teleport Aliado", 60, "Wizard"),
            [16] = new("Barrera del Alma", 40, "Wizard"),
            [17] = new("Bola de Energía", 12, "Wizard"),
            [18] = new("Defensa", 20, "Elf"),
            [19] = new("Falling Slash", 10, "Dark Knight"),
            [20] = new("Estocada", 10, "Dark Knight"),
            [21] = new("Uppercut", 10, "Dark Knight"),
            [22] = new("Ciclón", 12, "Dark Knight"),
            [23] = new("Tajo", 10, "Dark Knight"),
            [24] = new("Triple Disparo", 12, "Elf"),
            [26] = new("Curación", 12, "Elf"),
            [27] = new("Mayor Defensa", 30, "Elf"),
            [28] = new("Mayor Daño", 30, "Elf"),
            [38] = new("Descomposición", 20, "Summoner"),
            [39] = new("Tormenta de Hielo", 40, "Wizard"),
            [40] = new("Nova", 180, "Wizard"),
            [58] = new("Nova (carga)", 0, "Wizard"),
            [233] = new("Expansión de la Magia", 200, "Wizard"),
            [41] = new("Twisting Slash", 25, "Dark Knight"),
            [42] = new("Golpe Furioso", 30, "Dark Knight"),
            [43] = new("Death Stab", 35, "Dark Knight"),
            [44] = new("Crescent Moon Slash", 30, "Dark Knight"),
            [45] = new("Lanza", 25, "Dark Knight"),
            [46] = new("Lluvia de Estrellas", 40, "Dark Knight"),
            [47] = new("Empalar", 30, "Dark Knight"),
            [48] = new("Swell Life", 30, "Dark Knight"),
            [49] = new("Aliento de Fuego", 25, "Dark Knight"),
            [50] = new("Llama del Mal", 40, "Dark Knight"),
            [51] = new("Flecha de Hielo", 14, "Elf"),
            [52] = new("Penetración", 25, "Elf"),
            [55] = new("Fire Slash", 20, "Magic Gladiator"),
            [56] = new("Power Slash", 20, "Magic Gladiator"),
            [57] = new("Spiral Slash", 25, "Magic Gladiator"),
            [59] = new("Combo", 0, "Dark Knight"),
            [60] = new("Force", 15, "Dark Lord"),
            [61] = new("Fire Burst", 20, "Dark Lord"),
            [62] = new("Earthshake", 30, "Dark Lord"),
            [66] = new("Force Wave", 20, "Dark Lord"),
            [73] = new("Rayos de Maná", 40, "Summoner"),
            [74] = new("Explosión de Fuego", 50, "Summoner"),
            [76] = new("Tormenta de Plasma", 90, "Summoner"),
            [77] = new("Flecha Infinita", 40, "Elf"),
            [78] = new("Grito de Fuego", 60, "Summoner"),
        };

        public static string GetName(ushort skillId)
            => Skills.TryGetValue(skillId, out var info) ? info.Name : $"Skill {skillId}";

        public static SkillInfo? Get(ushort skillId)
            => Skills.TryGetValue(skillId, out var info) ? info : null;

        public static IEnumerable<(ushort Id, SkillInfo Info)> All => Skills.Select(kv => (kv.Key, kv.Value));
    }
}
