using FDG.Stages;
using NUnit.Framework;

namespace FDG.Tests
{
    // Bug hunt 2026-11-28 (GF Horde): the priority pick's hovers ("The priority roll was a 6 - you choose ...") said
    // "Holding it at the end of a wave is worth 20 extra points." in every Horde game. Horde Mode v3.6.0 pays at the end
    // of rounds 3, 6, 9 and 12: +20pts for the priority objective in GF / AoF, +15pts in GF: Firefight / AoF: Skirmish;
    // Quest Horde pays the party XP (+1 per held objective with the priority, times the wave).
    public class HordePriorityHoverTests
    {
        [TestCase(EGameSystem.GrimdarkFuture, EGameMode.Horde, "worth 20 extra points")]
        [TestCase(EGameSystem.AgeOfFantasy, EGameMode.Horde, "worth 20 extra points")]
        [TestCase(EGameSystem.GFFirefight, EGameMode.Horde, "worth 15 extra points")]
        [TestCase(EGameSystem.AoFSkirmish, EGameMode.Horde, "worth 15 extra points")]
        [TestCase(EGameSystem.GFStarQuest, EGameMode.StarQuestHorde, "+1 XP for each objective")]
        public void PriorityHover_SaysWhatThisGamesHordeBookPays(EGameSystem system, EGameMode mode, string expected)
        {
            GameSettings settings = GameSettings.GetDefault();
            settings.GameSystem = system;
            settings.GameMode = mode;

            string worth = HordePlacement.PriorityWorth(settings);

            Assert.That(worth, Does.Contain(expected));
            if (mode == EGameMode.Horde) Assert.That(worth, Does.Contain("rounds 3, 6, 9 and 12"));
        }
    }
}
