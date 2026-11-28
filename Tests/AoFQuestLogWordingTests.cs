using System.Linq;
using System.Threading.Tasks;
using FDG.Data;
using FDG.GameModel;
using FDG.Stages;
using NUnit.Framework;

namespace FDG.Tests
{
    /// <summary>
    /// Bug hunt 2026-11-28 (run 8, AoF: Quest missions). The battle report of an AoF: Quest mission named
    /// the wrong game and the wrong book's words: every one of 16 sweep games opened with "Star Quest: 5
    /// search tokens are placed", the Awareness roll read "Star Quest: Alarmed - rolled 1, alertness +1
    /// more", and the Treasure Map event (AoFQ Campaign Builder 2.1.0, event 43) placed its tokens as
    /// "(Treasure Holopad)" - Star Quest's name for it.
    /// </summary>
    [TestFixture]
    public class AoFQuestLogWordingTests
    {
        private static (TestGameContext Context, RecordingTextOutput Log) Make(EGameSystem system, EGameMode mode = EGameMode.StarQuestMission)
        {
            var store = GameDataStore.GameDataStoreBuilder.GetDefault();
            GameSettings settings = GameSettings.GetDefault();
            settings.GameSystem = system;
            settings.GameMode = mode;
            settings.DiceSeed = 7;
            var log = new RecordingTextOutput();
            return (new TestGameContext(store, new FixedFaceDiceRoller(1), textOutput: log, settings: settings), log);
        }

        [Test]
        public async Task TreasureMap_PlacesItsTokens_UnderTheAoFQuestName()
        {
            var (context, log) = Make(EGameSystem.AoFQuest);
            await QuestChallenges.RollRandomEvent(context, forced: 43);
            string[] lines = log.Entries.Select(e => e.Message).ToArray();
            Assert.That(lines.Any(l => l.Contains("search token") && l.Contains("(Treasure Map)")), Is.True,
                string.Join("\n", lines));
            Assert.That(lines.Any(l => l.Contains("Holopad") || l.Contains("Star Quest")), Is.False,
                string.Join("\n", lines));
            Assert.That(lines.Any(l => l.Contains("1 search token is placed")), Is.True, "one token, singular");
        }

        [Test]
        public void AwarenessRoll_DoesNotCallTheGameStarQuest()
        {
            var (context, log) = Make(EGameSystem.AoFQuest);
            QuestProgress q = GameProgressUtilities.GetQuestProgress(context.GameDataStore);
            q.AlertLevel = "Alarmed";
            GameProgressUtilities.SetQuestProgress(context.GameDataStore, q);
            Assert.That(QuestChallenges.ExtraAlertness(context), Is.EqualTo(1), "Alarmed: +1 on a 1");
            string line = log.Entries.Single().Message;
            Assert.That(line, Does.Not.Contain("Star Quest"));
            Assert.That(line, Does.StartWith("Quest: Alarmed - rolled 1"));
        }

        [Test]
        public void SkillAndTargetingReasons_DoNotNameStarQuest()
        {
            // The Objective skill outside a mission (an AoF: Quest Horde game) said "Only in Star Quest missions.",
            // and a hidden hero "Can't be targeted this round (Star Quest skill)." in both Quest games.
            var (context, _) = Make(EGameSystem.AoFQuest, EGameMode.StarQuestHorde);
            string? reason = QuestMission.MissionSkills.First(s => s.Name == QuestMission.ObjectiveSkillName)
                .Unavailable(context, null!); // the hero is never read outside a mission
            Assert.That(reason, Is.EqualTo("Only in Quest missions."));
            Assert.That(QuestFlags.HiddenReason, Does.Not.Contain("Star Quest"));
        }

        [Test]
        public void StarQuest_KeepsItsOwnName()
        {
            var (context, log) = Make(EGameSystem.GFStarQuest);
            QuestProgress q = GameProgressUtilities.GetQuestProgress(context.GameDataStore);
            q.AlertLevel = "Full Assault";
            GameProgressUtilities.SetQuestProgress(context.GameDataStore, q);
            QuestChallenges.ExtraAlertness(context);
            Assert.That(log.Entries.Single().Message, Does.StartWith("Star Quest: Full Assault - rolled 1"));
        }
    }
}
