using FDG.Data;
using FDG.Missions;
using FDG.Players;
using FDG.Rules.Foundation;
using FDG.Rules.Tokens;
using FDG.Stages;
using FDG.StateMachine;
using NUnit.Framework;

namespace FDG.Tests
{
    /// <summary>Unit Psychology (Advanced Rulebooks 3.6.0, GF p47 / GFF p44 / AoF p47 / AoFS p44).</summary>
    [TestFixture]
    public class UnitPsychologyTests
    {
        private GameDataStore _store = null!;
        private TestGameContext _context = null!;
        private PlayerID _me, _them;

        private void Build(EAdvancedRules rules, int die = 4)
        {
            _store = GameDataStore.GameDataStoreBuilder.GetDefault();
            GameSettings settings = GameSettings.GetDefault();
            settings.AdvancedRules = rules;
            _context = new TestGameContext(_store, new FixedDiceRoller(die), settings: settings);
            _me = new PlayerID(Guid.NewGuid());
            _them = new PlayerID(Guid.NewGuid());
            _store.Create(new TeamData(1, new List<PlayerID> { _me }));
            _store.Create(new TeamData(2, new List<PlayerID> { _them }));
        }

        private UnitData Unit(PlayerID owner, Position at, int points, int models = 3)
        {
            var bindings = new List<DataBinding<ModelData>>();
            for (int i = 0; i < models; i++)
            {
                var model = new ModelData(0.5f, new List<Weapon>(), new Position(at.x + i * 1.1f, at.z), _store);
                bindings.Add(_store.GetDataBinding<ModelData>(_store.Create(model)));
            }
            var unit = new UnitData(owner, $"Unit{_store.GetAllValues<UnitData>().Count() + 1}", quality: 4, defense: 4,
                modelBindings: bindings) { PointCost = points };
            _store.Create(unit);
            return unit;
        }

        private Dictionary<IModel, IUnit> ModelMap() =>
            _context.TableState.Units.Objects.SelectMany(u => u.Models.Select(m => (m, u))).ToDictionary(p => p.m, p => p.u);

        [Test]
        public void Intimidation_FiftyPercentMorePoints_Seizes_HalfStrengthCountsHalf()
        {
            Build(EAdvancedRules.Intimidation);
            var objective = new ObjectiveData(new Position(36f, 24f), _store);
            _store.Create(objective);
            Unit(_me, new Position(35f, 24.5f), points: 150);
            UnitData theirs = Unit(_them, new Position(35f, 23.0f), points: 100);
            var near = new HashSet<PlayerID> { _me, _them };

            Assert.That(UnitPsychology.Intimidate(_context, objective, ModelMap(), near), Is.EqualTo(_me), "150 vs 100: exactly 50% more");

            Build(EAdvancedRules.Intimidation);
            objective = new ObjectiveData(new Position(36f, 24f), _store);
            _store.Create(objective);
            Unit(_me, new Position(35f, 24.5f), points: 149);
            Unit(_them, new Position(35f, 23.0f), points: 100);
            Assert.That(UnitPsychology.Intimidate(_context, objective, ModelMap(), new HashSet<PlayerID> { _me, _them }), Is.Null,
                "149 vs 100 is not 50% more");

            // The book's example: 200 pts at half strength (worth 100) against 150 - the 150 seizes it.
            Build(EAdvancedRules.Intimidation);
            objective = new ObjectiveData(new Position(36f, 24f), _store);
            _store.Create(objective);
            UnitData mine = Unit(_me, new Position(35f, 24.5f), points: 200, models: 4);
            foreach (ModelData m in mine.Models.Take(2).Cast<ModelData>()) m.DealWounds(m.TotalWounds);
            Unit(_them, new Position(35f, 23.0f), points: 150);
            Assert.That(UnitPsychology.Intimidate(_context, objective, ModelMap(), new HashSet<PlayerID> { _me, _them }), Is.EqualTo(_them));

            // Off: no seizing.
            Build(EAdvancedRules.None);
            objective = new ObjectiveData(new Position(36f, 24f), _store);
            _store.Create(objective);
            Unit(_me, new Position(35f, 24.5f), points: 500);
            Unit(_them, new Position(35f, 23.0f), points: 100);
            Assert.That(UnitPsychology.Intimidate(_context, objective, ModelMap(), new HashSet<PlayerID> { _me, _them }), Is.Null);
        }

        [Test]
        public async Task Panic_OnAOne_PanicsInsteadOfShaken_OtherwiseNot()
        {
            Build(EAdvancedRules.Panic, die: 1);
            UnitData unit = Unit(_me, new Position(10f, 10f), 100);
            Assert.That(await UnitPsychology.TryPanic(_context, unit), Is.True);
            Assert.That(unit.Tokens.HasToken(TokenType.Panicking), Is.True);

            Build(EAdvancedRules.Panic, die: 2);
            unit = Unit(_me, new Position(10f, 10f), 100);
            Assert.That(await UnitPsychology.TryPanic(_context, unit), Is.False);

            Build(EAdvancedRules.None, die: 1);
            unit = Unit(_me, new Position(10f, 10f), 100);
            Assert.That(await UnitPsychology.TryPanic(_context, unit), Is.False, "off");
        }

        [Test]
        public void Frenzy_OnAOne_AfterDestroyingAUnit_ByShootingOrMelee()
        {
            Build(EAdvancedRules.Frenzy, die: 1);
            UnitData killer = Unit(_me, new Position(10f, 10f), 100);
            UnitData dead = Unit(_them, new Position(20f, 10f), 100);
            UnitPsychology.UnitDestroyed(_context, dead, killer, EKillCause.Spell);
            Assert.That(UnitPsychology.IsFrenzied(killer), Is.False, "spells don't count");
            UnitPsychology.UnitDestroyed(_context, dead, killer, EKillCause.Shooting);
            Assert.That(UnitPsychology.IsFrenzied(killer), Is.True);

            Build(EAdvancedRules.Frenzy, die: 2);
            killer = Unit(_me, new Position(10f, 10f), 100);
            dead = Unit(_them, new Position(20f, 10f), 100);
            UnitPsychology.UnitDestroyed(_context, dead, killer, EKillCause.Melee);
            Assert.That(UnitPsychology.IsFrenzied(killer), Is.False);
        }

        [Test]
        public void Suppression_FriendsWithin6_GetAMarker_AndEachMarkerCosts()
        {
            Build(EAdvancedRules.Suppression);
            UnitData dead = Unit(_me, new Position(10f, 10f), 100);
            UnitData near = Unit(_me, new Position(10f, 15f), 100);
            UnitData far = Unit(_me, new Position(10f, 30f), 100);
            UnitData enemy = Unit(_them, new Position(13f, 10f), 100);
            foreach (ModelData m in dead.Models.Cast<ModelData>()) m.DealWounds(m.TotalWounds); // it is gone - measure to where it fell
            UnitPsychology.UnitDestroyed(_context, dead, enemy, EKillCause.Shooting);
            Assert.That(UnitPsychology.Markers(near), Is.EqualTo(1));
            Assert.That(UnitPsychology.Markers(far), Is.EqualTo(0), "over 6\" away");
            Assert.That(UnitPsychology.Markers(enemy), Is.EqualTo(0), "only friendly units");

            UnitPsychology.AddMarker(_context, near, "test");
            Assert.That(UnitPsychology.HitModifier(near, isSpell: false), Is.EqualTo(-2));
            Assert.That(UnitPsychology.HitModifier(near, isSpell: true), Is.EqualTo(0));
            Assert.That(UnitPsychology.MoraleModifier(near), Is.EqualTo(-2));
            Assert.That(UnitPsychology.MoveChange(near), Is.EqualTo((-2f, -4f)));
            Assert.That(ExtraActions.MoraleModifier(near), Is.EqualTo(-2), "folded into the morale test's modifiers");

            UnitPsychology.Rested(_context, near);
            UnitPsychology.RoundEnd(_context);
            Assert.That(UnitPsychology.Markers(near), Is.EqualTo(0), "Rest removes all markers at the end of the round");
        }

        /// <summary>
        /// Bug hunt (GF: Firefight, 2026-11-28): "When a Hero is activated, you may remove 1 suppression marker from the
        /// Hero and their unit, and from all other friendly units within 12"" (GFF p44, GF p47; AoF / AoFS exhaustion the
        /// same). A Hero fielded on its own carries the Hero rule on its unit, not its model, and the lift only looked at
        /// model rules - so in play no Hero ever lifted a marker.
        /// </summary>
        [Test]
        public async Task Suppression_AHeroOnItsOwn_LiftsAMarkerFromItselfAndFriendsWithin12()
        {
            Build(EAdvancedRules.Suppression, die: 1); // every Morale Test fails, so only the Hero's lift can remove one
            UnitData hero = Unit(_me, new Position(10f, 10f), 100, models: 1);
            hero.AttachRuleDefinition(new FDG.Rules.Dispatch.ResolvedRule("Hero", FDG.Rules.Dispatch.CoreRuleCatalog.Hero));
            UnitData near = Unit(_me, new Position(10f, 20f), 100);
            UnitData far = Unit(_me, new Position(10f, 30f), 100);
            UnitData enemy = Unit(_them, new Position(14f, 10f), 100);
            foreach (UnitData u in new[] { hero, near, far, enemy }) UnitPsychology.AddMarker(_context, u, "test");

            await UnitPsychology.OnActivationStart(_context, hero);

            Assert.That(UnitPsychology.Markers(hero), Is.EqualTo(0), "the Hero lifts its own marker");
            Assert.That(UnitPsychology.Markers(near), Is.EqualTo(0), "a friendly unit within 12\"");
            Assert.That(UnitPsychology.Markers(far), Is.EqualTo(1), "over 12\" away");
            Assert.That(UnitPsychology.Markers(enemy), Is.EqualTo(1), "only friendly units");

            // A unit without a Hero lifts nothing - it only tests (and fails on the 1).
            await UnitPsychology.OnActivationStart(_context, far);
            Assert.That(UnitPsychology.Markers(far), Is.EqualTo(1));
        }

        /// <summary>
        /// Bug hunt (AoF army vs army, 2026-11-29): Age of Fantasy and AoF: Skirmish print this rule as "Exhaustion" with
        /// "exhaustion markers" (AoF p47, AoFS p44); GF and Firefight call it "Suppression". Every game showed GF's name,
        /// and the lobby hover was our summary, not the book's text.
        /// </summary>
        [TestCase(EGameSystem.AgeOfFantasy, "Exhaustion", "from the Hero and their unit, and")]
        [TestCase(EGameSystem.AoFSkirmish, "Exhaustion", "from the Hero, and from all other")]
        [TestCase(EGameSystem.GrimdarkFuture, "Suppression", "from the Hero and their unit, and")]
        [TestCase(EGameSystem.GFFirefight, "Suppression", "from the Hero, and from all other")]
        public void Suppression_IsNamedAndWordedAsThisGamesBookPrintsIt(EGameSystem system, string name, string heroClause)
        {
            var options = AdvancedRules.In(AdvancedRules.UnitPsychologyChapter, system).Where(o => o.Flag == EAdvancedRules.Suppression).ToList();
            Assert.That(options, Has.Count.EqualTo(1), "one entry per game");
            Assert.That(options[0].Name, Is.EqualTo(name));
            string word = name.ToLowerInvariant();
            Assert.That(options[0].BookText, Does.StartWith($"Units get 1 {word} marker when one of the following things happens during the game:"));
            Assert.That(options[0].BookText, Does.Contain(heroClause));
            Assert.That(options[0].BookText, Does.Not.Contain(name == "Exhaustion" ? "suppression" : "exhaustion"));

            // The battle report and the prompt use the same word.
            var log = new RecordingTextOutput();
            _store = GameDataStore.GameDataStoreBuilder.GetDefault();
            GameSettings settings = GameSettings.GetDefault();
            settings.GameSystem = system;
            settings.AdvancedRules = EAdvancedRules.Suppression;
            _context = new TestGameContext(_store, new FixedDiceRoller(4), settings: settings, textOutput: log);
            _me = new PlayerID(Guid.NewGuid());
            _store.Create(new TeamData(1, new List<PlayerID> { _me }));
            UnitData unit = Unit(_me, new Position(10f, 10f), 100);
            UnitPsychology.AddMarker(_context, unit, "fought in melee");
            UnitPsychology.Rested(_context, unit);
            var lines = log.Entries.Select(e => e.Message).ToList();
            Assert.That(lines, Has.Some.StartsWith($"{name}: {unit.Name} gets a marker (fought in melee) - 1 now."));
            Assert.That(lines, Has.Some.StartsWith($"{name}: {unit.Name} rests"));
            Assert.That(ExtraActions.HitModifiers(unit, unit, isMelee: true, isSpell: false, 1f, settings).Select(m => m.Source),
                Has.Member(name), "the to-hit breakdown names it too");
        }

        [Test]
        public void Suppression_Off_GivesNoMarkers()
        {
            Build(EAdvancedRules.None);
            UnitData unit = Unit(_me, new Position(10f, 10f), 100);
            UnitPsychology.AddMarker(_context, unit, "test");
            Assert.That(UnitPsychology.Markers(unit), Is.EqualTo(0));
        }

        [Test]
        public void AdvancedRules_NotInTheQuestGames()
        {
            GameSettings settings = GameSettings.GetDefault();
            settings.AdvancedRules = EAdvancedRules.Intimidation | EAdvancedRules.Suppression;
            Assert.That(AdvancedRules.Enabled(settings), Is.EqualTo(settings.AdvancedRules));
            settings.GameSystem = EGameSystem.GFStarQuest;
            Assert.That(AdvancedRules.Enabled(settings), Is.EqualTo(EAdvancedRules.None));
        }
    }
}
