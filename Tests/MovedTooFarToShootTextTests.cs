using FDG.Stages;
using NUnit.Framework;

namespace FDG.Tests
{
    /// <summary>
    /// Bug hunt (GF: Firefight, 2026-11-28): the reason a unit can't shoot after moving too far is shown in the Pass
    /// button's hover and the battle report. It read "Moved 7.999001 inches, when max to move and shoot for Warrior  is 4."
    /// (raw float, double space), and the Pass hover added a second full stop to every reason ("has already moved..").
    /// </summary>
    [TestFixture]
    public class MovedTooFarToShootTextTests
    {
        [Test]
        public void TheDistances_ReadAsAPlayerMeasuresThem()
        {
            string reason = ChooseActionStage.MovedTooFarToShoot("Warrior ", 7.999001f, 4f);
            Assert.That(reason, Is.EqualTo("Moved 8\" - more than the 4\" Warrior can move and still shoot."));
            Assert.That(ChooseActionStage.MovedTooFarToShoot("Bikers", 9.26f, 6.5f),
                Is.EqualTo("Moved 9.3\" - more than the 6.5\" Bikers can move and still shoot."));
        }

        [Test]
        public void AReason_EndsInOneFullStop()
        {
            Assert.That(ChooseActionStage.Sentence("Warrior has already moved."), Is.EqualTo("Warrior has already moved."));
            Assert.That(ChooseActionStage.Sentence("No enemies within melee range"), Is.EqualTo("No enemies within melee range."));
        }
    }
}
