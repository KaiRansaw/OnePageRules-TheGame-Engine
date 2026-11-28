using FDG.Data;
using FDG.Presentation.Beats;
using FDG.Rules.Definitions;
using FDG.Rules.Dispatch;
using FDG.Rules.Dispatch.Contexts;
using FDG.Rules.Foundation;
using FDG.StageResolution.Requests;
using FDG.Utilities;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;

namespace FDG.Stages
{

    public class ChooseActionStage : StageBase<IUnitActionContext>
    {
        // The amber the Shaken banners use (MoraleUtilities' / SpilloutExecutor's copies are private).
        private static readonly TextColor ShakenRecoveryBannerColor = new TextColor(255, 170, 60, 255);

        public StageBinding ToMovement;
        public StageBinding ToCharge;
        public StageBinding ToShoot;
        public StageBinding ToCast;
        public StageBinding ToCustomAction;
        public StageBinding ToDisembark;
        public StageBinding ToEmbark;
        public StageBinding ToTeleport;
        public StageBinding ToStorm;
        public StageBinding ToQuestAction;
        public StageBinding ToBeforeAttackAction;
        public StageBinding ToReconcileEndOfActivation;

        // #248: un-pick the activated unit and return to unit selection. Offered (AllowCancel) only while
        // the activation is pristine — nothing moved, attacked, or otherwise committed — so re-activating
        // this unit later replays ActivationStartStage against unchanged state.
        public StageBinding ToBackOut;

        public const string MOVEMENT_CHOICE_NAME = "Move";
        public const string CHARGE_CHOICE_NAME = "Charge";
        public const string SHOOT_CHOICE_NAME = "Shoot";
        public const string CAST_CHOICE_NAME = "Cast";
        public const string PASS_CHOICE_NAME = "Pass";

        public ChooseActionStage(IGameContext gameContext, IStateMachineLayer<IUnitActionContext> parent) : base(gameContext, parent)
        {
            ToMovement = new StageBinding(this);
            ToCharge = new StageBinding(this);
            ToShoot = new StageBinding(this);
            ToCast = new StageBinding(this);
            ToCustomAction = new StageBinding(this);
            ToDisembark = new StageBinding(this);
            ToEmbark = new StageBinding(this);
            ToTeleport = new StageBinding(this);
            ToStorm = new StageBinding(this);
            ToQuestAction = new StageBinding(this);
            ToBeforeAttackAction = new StageBinding(this);
            ToReconcileEndOfActivation = new StageBinding(this);
            ToBackOut = new StageBinding(this);
        }

        public override async Task Enter(IUnitActionContext context)
        {
            // #203: Choose Action is the hub every action loop passes through (shoot -> back, cast ->
            // back, layered actions...), so a yield here bounds the stack WITHIN an activation too - a
            // buggy action ping-pong (#200's livelock) then idles at constant depth until the watchdog
            // reports it, instead of killing the whole process.
            await Task.Yield();

            GameContext.LogDebug("Entered Choose Action.");

            // A unit that began its activation Shaken must stay idle for the whole activation and
            // recovers (the token clears) at the end of it. The decision turns on whether it was
            // Shaken when the activation *started* (snapshotted in UnitActionContext.Reset), not on
            // what it's done since: a unit that becomes Shaken mid-activation (charge then lose the
            // melee) keeps the token for its next activation. Clearing here is observably the same as
            // clearing at end of activation — nothing reads Shaken between now and end-of-turn, and
            // objectives reconcile at end of round. (#008)
            // Star Quest: status conditions are checked when the hero activates (Afflicted, Crippled...).
            // Campaign hero skills used to be applied here (the v3.5.1 Firefight auras). Campaign Rules
            // v3.6.0 has no activation-time hero auras - its skills are ordinary rule definitions or
            // once-per-game effects - so there is nothing to do on activation any more. See WorkItems/410.

            if (!context.QuestActivationChecked && QuestActions.IsQuestGame(GameContext))
            {
                context.QuestActivationChecked = true;
                UnitData activeHero = context.ActivatingUnit.GetValue();
                if (activeHero.IsQuestHero) await QuestTreasure.OnActivated(GameContext, activeHero);
                else await QuestTreasure.OnEnemyActivated(GameContext, activeHero); // Poison Grenade
                if (!activeHero.GetIsAlive())
                {
                    context.PendingQuestAction = QuestActions.EndActivationOption;
                    await ToQuestAction.Activate(context);
                    return;
                }
            }

            // Star Quest: a Shaken hero that knows Rally (or Steel Will) may use it (its skill action) instead of staying idle.
            string? rallyName = context.ActivatingUnit.GetValue() is { IsQuestHero: true } maybeShaken
                ? new[] { "Rally", "Steel Will" }.FirstOrDefault(n => QuestActions.Sheet(maybeShaken)?.Skills.Contains(n) == true)
                : null;
            if (context.StartedActivationShaken && QuestActions.IsQuestGame(GameContext) && context.QuestSkillsUsed == 0
                && context.ActivatingUnit.GetValue() is { IsQuestHero: true } shakenHero && rallyName != null)
            {
                bool rally = await GameContext.PlayerRequester.RequestDecision<YesNoRequest, bool>(new YesNoRequest(
                    shakenHero.PlayerID, $"{shakenHero.Name} is Shaken. Use {rallyName} to stop being Shaken?", defaultAnswer: true,
                    displayName: $"{shakenHero.Name}: {rallyName}?"));
                if (rally && QuestSkill.Find(rallyName) is { } rallySkill)
                {
                    context.QuestSkillsUsed++;
                    await rallySkill.Use(GameContext, shakenHero);
                    context.ClearStartedActivationShaken();
                }
            }

            // Unit Psychology - Panic: "the opponent may control it for that activation" (house rules C).
            if (!context.HasMoved && context.ExtraAction == null
                && await UnitPsychology.PanicActivation(GameContext, context.ActivatingUnit.GetValue()))
            {
                await ToReconcileEndOfActivation.Activate(context);
                return;
            }

            // Extra Actions: a Shaken unit may still use Last Stand, Hunker Down or Defensive Stance. Asked once,
            // on the first visit (nothing has happened yet); "Pass" is the ordinary idle-and-recover.
            if (context.StartedActivationShaken && !context.HasMoved && context.ExtraAction == null)
            {
                bool routedByExtraAction = await OfferShakenExtraActions(context);
                if (routedByExtraAction) return;
            }

            if (context.StartedActivationShaken)
            {
                IUnit activatingUnit = context.ActivatingUnit.GetValue();
                activatingUnit.Tokens.RemoveTokens(TokenType.Shaken);

                // #422: Aircraft is the one unit that cannot stay idle. Its rule reads "may only use
                // Advance actions, moving in a straight line, and adding 30" to its total move (EVEN IF
                // SHAKEN)" - the parenthesis is the whole point: an aeroplane that stops flying falls out
                // of the sky, so a Shaken Aircraft still makes its forced move. The engine hovered it in
                // place instead, which is both wrong and unreachable on a real table.
                //
                // It still gets no attack. The forced Advance returns here, and on that second pass
                // StartedActivationShaken is still set while HasMoved is now true, so this branch ends the
                // activation before the shoot option is ever offered - which is exactly what Shaken means.
                // The idle banner is suppressed on that second pass: the unit did not idle, it flew.
                bool aircraftMustFly = !context.HasMoved
                    && AircraftRules.IsAircraft(activatingUnit)
                    && GetCanMove(context, out _);
                if (aircraftMustFly)
                {
                    await GameContext.Announce(
                        $"{activatingUnit.Name} is Shaken, but an Aircraft cannot hover - it makes its "
                        + "forced Advance and recovers.",
                        ShakenRecoveryBannerColor, EBannerTier.Toast);
                    await ToMovement.Activate(context);
                    return;
                }

                // #278: recovery gets a Toast (tier-2) banner, not just a log line — amber, matching the
                // Shaken banners it bookends. Announce logs the same text, so the log record is kept.
                if (!context.HasMoved)
                {
                    await GameContext.Announce(
                        $"{activatingUnit.Name} is Shaken - stays idle this activation and recovers.",
                        ShakenRecoveryBannerColor, EBannerTier.Toast);
                    RestIfIdle(context);
                }

                await ToReconcileEndOfActivation.Activate(context);
                return;
            }

            //Note that in the future, this should get optional actions somehow, like spellcasting.

            var __gGateMove = global::FDG.Ai.Tactician.Search.SearchTiming.Start();
            bool canMove = GetCanMove(context, out string cantMoveReason);
            global::FDG.Ai.Tactician.Search.SearchTiming.Stop(global::FDG.Ai.Tactician.Search.SearchTiming.Stage.GateMove, __gGateMove);
            var __gGateCharge = global::FDG.Ai.Tactician.Search.SearchTiming.Start();
            bool canCharge = GetCanCharge(context, out string cantChargeReason);
            global::FDG.Ai.Tactician.Search.SearchTiming.Stop(global::FDG.Ai.Tactician.Search.SearchTiming.Stage.GateCharge, __gGateCharge);
            var __gGateShoot = global::FDG.Ai.Tactician.Search.SearchTiming.Start();
            bool canShoot = GetCanShoot(GameContext, context, out string cantShootReason);
            global::FDG.Ai.Tactician.Search.SearchTiming.Stop(global::FDG.Ai.Tactician.Search.SearchTiming.Stage.GateShoot, __gGateShoot);
            var __gGatePass = global::FDG.Ai.Tactician.Search.SearchTiming.Start();
            bool canPass = GetCanPass(GameContext, context, out string cantPassReason);
            global::FDG.Ai.Tactician.Search.SearchTiming.Stop(global::FDG.Ai.Tactician.Search.SearchTiming.Stage.GatePass, __gGatePass);

            // #033 — a unit with Caster(X) gets a "Cast" action whenever its army has an affordable spell.
            // Like custom actions, casting is layered (it doesn't end the turn), so moving does not consume
            // it — but #234 gates it on HasAttacked, per Caster(X)'s "at any point before attacking"
            // (GF v3.5.1). Only shown for casters (no point graying it out for every non-caster).
            var __gGateCast = global::FDG.Ai.Tactician.Search.SearchTiming.Start();
            bool isCaster = SpellTargeting.IsCaster(GameContext, context.ActivatingUnit.GetValue());
            string cantCastReason = null;
            bool canCast = isCaster && GetCanCast(context, out cantCastReason);
            global::FDG.Ai.Tactician.Search.SearchTiming.Stop(global::FDG.Ai.Tactician.Search.SearchTiming.Stage.GateCast, __gGateCast);

            // Extra Actions: a declaration that never happened (the player backed out of the shot or the move
            // it led to) is withdrawn, so the menu is the pristine one again.
            RevertAbandonedExtraAction(context);

            // Extra Actions: what the declared action still allows.
            switch (context.ExtraAction)
            {
                case ExtraActions.FocusedFire:
                case ExtraActions.CoveringFire:
                    if (canMove) { canMove = false; cantMoveReason = $"{context.ExtraAction} is a Hold action."; }
                    if (canCharge) { canCharge = false; cantChargeReason = $"{context.ExtraAction} is a Hold action."; }
                    break;
                case ExtraActions.StealthMove:
                    if (canShoot) { canShoot = false; cantShootReason = "Stealth Move - may not shoot."; }
                    if (canCharge) { canCharge = false; cantChargeReason = "Stealth Move is an Advance."; }
                    break;
                case ExtraActions.HeavyCharge:
                    if (canShoot) { canShoot = false; cantShootReason = "Heavy Charge is a Charge action."; }
                    if (canCharge && !InContactWithHeavyChargeTarget(context))
                    {
                        canCharge = false;
                        cantChargeReason = "Heavy Charge - not in contact with an enemy that was 3\" to 6\" away.";
                    }
                    break;
            }

            // Unit Psychology - Frenzy: "must either shoot at the closest available enemy ... or must charge the
            // closest enemy unit, and if neither is possible, then the unit ends its activation". It may Hold or
            // Advance and shoot (only the closest enemy - the shooting stage holds it to that), or charge; no casting,
            // no other ability actions, and no Pass while it can still shoot or charge.
            bool frenzied = UnitPsychology.IsFrenzied(context.ActivatingUnit.GetValue());
            if (frenzied)
            {
                const string frenzyReason = "Frenzied - must shoot or charge the closest enemy.";
                if (canCast) { canCast = false; cantCastReason = frenzyReason; }
                if (canPass && (canShoot || canCharge)) { canPass = false; cantPassReason = frenzyReason; }
                if (!canShoot && !canCharge && context.HasMoved == false && !HasRangedWeapon(context))
                {
                    // Nothing to shoot with and no charge to make: "the unit ends its activation".
                    canMove = false;
                    cantMoveReason = frenzyReason;
                }
            }

            // Last Stand: "can't use any special rules that require picking a target (ex.: Caster)".
            bool lastStand = ExtraActions.InLastStand(context.ActivatingUnit.GetValue());
            if (lastStand && canCast)
            {
                canCast = false;
                cantCastReason = "Last Stand - can't use rules that pick a target.";
            }

            // #100 — RestrictActions (Immobile, Artillery's Hold-only facet): a passive rule at this hook may
            // limit which action types the unit can declare. The Move menu option covers Advance/Rush, Charge
            // covers Charge; shooting is a sub-step of Hold and isn't gated here. A unit restricted to [Hold]
            // (Immobile) thus loses Move and Charge but may still Hold-and-shoot.
            var __gGateAllowed = global::FDG.Ai.Tactician.Search.SearchTiming.Start();
            IReadOnlySet<EActionType>? allowedActions = CollectAllowedActions(context);
            global::FDG.Ai.Tactician.Search.SearchTiming.Stop(global::FDG.Ai.Tactician.Search.SearchTiming.Stage.GateAllowed, __gGateAllowed);
            if (allowedActions != null)
            {
                if (canMove && !allowedActions.Contains(EActionType.Advance) && !allowedActions.Contains(EActionType.Rush))
                {
                    canMove = false;
                    cantMoveReason = "Immobile.";
                }

                if (canCharge && !allowedActions.Contains(EActionType.Charge))
                {
                    canCharge = false;
                    cantChargeReason = "Immobile.";
                }
            }

            // Star Quest: within 1" of an enemy a unit must charge rather than pass - but a unit that CAN'T charge
            // (no melee weapons) would then have nothing legal left and stall the game, so it may pass.
            if (!canPass && !canCharge && QuestActions.IsQuestGame(GameContext)
                && ForcedChargeUtilities.AnyEnemyWithinStandoff(GameContext, context.ActivatingPlayer(), context.ActivatingUnit.GetValue()))
            {
                canPass = true;
                cantPassReason = null;
            }

            // #390 — the #206 obligation binds Shoot as well as Pass. A unit inside the standoff band owes a
            // charge; shooting would set HasAttacked, which closes the charge gate AND satisfies GetCanPass's
            // engaged short-circuit - the shot would both dodge and dissolve the obligation. Only gated while a
            // charge is actually available: a unit that cannot charge (Immobile, aircraft-only targets, nothing
            // to swing) keeps its shot. Cast, Move (reposition out) and ability actions stay - none of them
            // close the charge window.
            if (canShoot && ShootWouldForfeitObligatedCharge(GameContext, context, canCharge))
            {
                canShoot = false;
                cantShootReason = "Within 1\" of an enemy - must charge; shooting would forfeit the charge.";
            }

            // #197 Instinctive — "WHEN THIS MODEL IS ACTIVATED, if it is able to shoot/charge an enemy
            // unit, then it must immediately attack the closest valid target". The condition is read ONCE,
            // on this stage's first visit of the activation (which is the moment of activation: the only
            // stages before it are ActivationStart and the Surprise Attack burst). If the unit could not
            // attack then, it is unconstrained for the whole activation - it moves and attacks normally,
            // even if the move brings an enemy into range. That is the owner's rules clarification of
            // 2026-07-31, and it is why the decision is STAMPED rather than re-derived: re-checking each
            // menu visit would compel a unit the rule never touched.
            //
            // While compelled: Move, Pass, Cast and every ability action drop out until the attack is
            // taken; BOTH attack kinds stay offered when both apply - the rule compels the target, not
            // which kind of attack. Once the unit has attacked, canShoot/canCharge are false (their gates
            // read HasAttacked) so the menu is normal again. The target half - WHICH enemy - lives in the
            // choosers, narrowed before the request is issued so the AI complies by construction (P20).
            IUnit compelCandidate = context.ActivatingUnit.GetValue();
            if (!context.HasMoved && !context.HasAttacked
                && !compelCandidate.Tokens.HasToken(TokenType.CompelledToAttack)
                && (canShoot || canCharge)
                && Rules.Dispatch.CapabilityRuleQueries.MustAttackClosestSource(
                       compelCandidate, GameContext.RuleEvaluator) != null)
            {
                // Cleared at end of activation; its presence is what the choosers and the authored +1
                // rider both read, so a unit that merely HAS the rule gets neither.
                compelCandidate.Tokens.AddToken(new Rules.Tokens.Token(TokenType.CompelledToAttack, 1,
                    new TokenClearTrigger.ActivationEnd()));
            }

            string? compelSource = compelCandidate.Tokens.HasToken(TokenType.CompelledToAttack)
                ? Rules.Dispatch.CapabilityRuleQueries.MustAttackClosestSource(
                    compelCandidate, GameContext.RuleEvaluator)
                : null;
            bool compelledToAttackNow = compelSource != null && (canShoot || canCharge);
            if (compelledToAttackNow)
            {
                string mustAttackReason = $"{compelSource} - must attack the closest target first.";
                if (canMove) { canMove = false; cantMoveReason = mustAttackReason; }
                if (canPass) { canPass = false; cantPassReason = mustAttackReason; }
                if (canCast) { canCast = false; cantCastReason = mustAttackReason; }
            }

            // #010 — special rules contribute custom actions (e.g. a Caster's spell) by carrying an
            // ActivatedAbility that triggers at this hook. GatherOffers returns one offer per affordable,
            // available such ability; each surfaces below as its own action. A unit compelled to attack
            // (#197 Instinctive, above) gets none of them - the menu is the attack, so the offers are not
            // gathered at all rather than greyed one by one.
            var __gGateOffers = global::FDG.Ai.Tactician.Search.SearchTiming.Start();
            IReadOnlyList<AbilityOffer> customActionOffers = compelledToAttackNow
                ? Array.Empty<AbilityOffer>()
                : GameContext.RuleEvaluator.GatherOffers(
                    new ActionChoiceContext(context.ActivatingUnit.GetValue()));
            if (lastStand)
            {
                customActionOffers = customActionOffers.Where(o => !ExtraActions.PicksATarget(o)).ToList();
            }
            if (frenzied) customActionOffers = Array.Empty<AbilityOffer>();
            global::FDG.Ai.Tactician.Search.SearchTiming.Stop(global::FDG.Ai.Tactician.Search.SearchTiming.Stage.GateOffers, __gGateOffers);

            List<string> validOptions = new List<string>();
            List<StringSelectionRequest.InvalidOption> invalidOptions = new List<StringSelectionRequest.InvalidOption>();

            Dictionary<string, Func<Task>> outcomes = new Dictionary<string, Func<Task>>();

            // #370 — an ability action is listed by its rule NAME and nothing else ("Courage Buff"), which
            // says nothing about what taking it does; the built-in actions at least explain themselves when
            // greyed out. Every such rule already carries a player-facing Description, so each offer-derived
            // entry below records it here and the request hands it to the front ends as option subtext (GUI:
            // under the button; CLI: indented under the numbered line). Not OptionRules (#336): that exists
            // to underline a rule name sitting INSIDE a longer label and hover its text, and the whole label
            // here IS the rule name - hiding the only explanation behind a hover is the bug, not the fix.
            Dictionary<string, string> optionDescriptions = new Dictionary<string, string>(StringComparer.Ordinal);

            // #369 — a buff's description is written in terms of the rule it CONFERS ("...which gains
            // Courage for its next relevant roll"), and that rule is the one the player does not know.
            // Each name the ability's effect references is passed alongside its own description so a front
            // end can make it hoverable where it already sits in the subtext, the same treatment weapon
            // rules get (#292/#336). Keyed by option string, pointed at the DESCRIPTION rather than the
            // label - which is why it is not OptionRules: the label here IS a rule name, so that matcher
            // would underline the "Courage" inside "Courage Buff".
            Dictionary<string, List<StringSelectionRequest.OptionRule>> optionDescriptionRules =
                new Dictionary<string, List<StringSelectionRequest.OptionRule>>(StringComparer.Ordinal);

            void Describe(AbilityOffer describedOffer)
            {
                string? text = describedOffer.Definition?.Description;
                if (string.IsNullOrWhiteSpace(text))
                {
                    return;
                }

                optionDescriptions[describedOffer.RuleName] = text!;

                List<StringSelectionRequest.OptionRule> referenced = ReferencedRules(describedOffer, text!);
                if (referenced.Count > 0)
                {
                    optionDescriptionRules[describedOffer.RuleName] = referenced;
                }
            }

            if(canMove)
            {
                validOptions.Add(MOVEMENT_CHOICE_NAME);
                outcomes.Add(MOVEMENT_CHOICE_NAME, async () => { if (!context.HasMoved) await UnitPsychology.OfferBoost(GameContext, context.ActivatingUnit.GetValue()); await ToMovement.Activate(context); });
            }
            else
            {
                invalidOptions.Add(new StringSelectionRequest.InvalidOption(MOVEMENT_CHOICE_NAME, cantMoveReason));
            }

            if(canCharge)
            {
                validOptions.Add(CHARGE_CHOICE_NAME);
                outcomes.Add(CHARGE_CHOICE_NAME, async () => { if (!context.HasMoved) await UnitPsychology.OfferBoost(GameContext, context.ActivatingUnit.GetValue()); await ToCharge.Activate(context); });
            }
            else
            {
                invalidOptions.Add(new StringSelectionRequest.InvalidOption(CHARGE_CHOICE_NAME, cantChargeReason));
            }

            if(canShoot)
            {
                validOptions.Add(SHOOT_CHOICE_NAME);
                outcomes.Add(SHOOT_CHOICE_NAME, () => ToShoot.Activate(context));
            }
            else
            {
                invalidOptions.Add(new StringSelectionRequest.InvalidOption(SHOOT_CHOICE_NAME, cantShootReason));
            }

            // #033 — Cast is only listed for casters (valid when an affordable spell exists, invalid with a
            // reason otherwise). Routes to CastSpellStage, which loops back here without ending the turn.
            if(isCaster)
            {
                if(canCast)
                {
                    validOptions.Add(CAST_CHOICE_NAME);
                    outcomes.Add(CAST_CHOICE_NAME, () => ToCast.Activate(context));
                }
                else
                {
                    invalidOptions.Add(new StringSelectionRequest.InvalidOption(CAST_CHOICE_NAME, cantCastReason));
                }
            }

            // #010 custom actions: one option per offer, labelled by the rule. Choosing it stashes the
            // offer on the context and routes to CustomActionStage, which resolves it and loops back here
            // WITHOUT setting HasMoved/HasAttacked — casting is a layered overlay, not an action that ends
            // the turn. A once-per-activation cost keeps it from being re-offered after use. A custom action
            // whose name collides with a built-in choice (or another custom action) is skipped and logged
            // rather than overwriting the outcome map.
            foreach (AbilityOffer offer in customActionOffers)
            {
                // "Cast" is only a reserved menu entry for casters (it isn't shown for anyone else), so a
                // non-caster custom action may still legitimately use that name; for a caster the first-class
                // Cast wins (it's already in outcomes, caught below).

                // #035 — Disembark is a custom action whose effect is movement (place within 6" of the
                // transport + un-embark), not a token-op, so it routes to DisembarkStage rather than the
                // generic CustomActionStage. It needs no pending-offer stash — DisembarkStage reads the
                // embarked token directly.
                //
                // Routed on the ability's EFFECT, not its rule NAME. Effect.Disembark exists for exactly
                // this purpose (a no-op marker the stage recognises), so matching the name instead was
                // reading the label off the thing while ignoring the thing — and it silently tied the
                // routing to one rule, when any rule authoring the effect should route the same way.
                if (offer.Ability.Effect is Effect.Disembark)
                {
                    if (!outcomes.ContainsKey(offer.RuleName))
                    {
                        validOptions.Add(offer.RuleName);
                        Describe(offer);
                        outcomes.Add(offer.RuleName, () => ToDisembark.Activate(context));
                    }
                    continue;
                }

                // #035 slice D / #097 — Embark's availability is spatial, so the gate is engine code rather
                // than a data condition. Boarding is the END of an entering move ("units may enter ... by
                // using any move action"), not a teleport: it is offered from contact only, and the approach
                // is an ordinary Move. So unlike every other action here, having MOVED does not disqualify
                // the unit — the move it just made IS the entering move. Attacking still does.
                //
                // A transport further off is listed GREYED with a "move up first" reason rather than
                // omitted, so the option stays discoverable from across the table: without it a player 5"
                // from their Rhino would see no Embark entry at all and no hint that walking over produces
                // one. The hint's reach is the unit's own Rush — the furthest it could close this activation.
                if (offer.Ability.Effect is Effect.Embark)
                {
                    if (context.HasAttacked || outcomes.ContainsKey(offer.RuleName)) continue;

                    UnitData self = context.ActivatingUnit.GetValue();

                    List<DataBinding<UnitData>> boardable = EmbarkStage.GetEmbarkableTransports(
                        GameContext, self, TransportUtilities.EmbarkContactDistanceInches);
                    if (boardable.Count > 0)
                    {
                        validOptions.Add(offer.RuleName);
                        Describe(offer);
                        outcomes.Add(offer.RuleName, () => ToEmbark.Activate(context));
                        continue;
                    }

                    List<DataBinding<UnitData>> withinReach = EmbarkStage.GetEmbarkableTransports(
                        GameContext, self,
                        MovementRuleQueries.EffectiveMaxRushDistance(self, GameContext.RuleEvaluator,
                            GameContext.TableState.Terrain.Objects.ToList()));
                    if (withinReach.Count > 0)
                    {
                        // Two different situations, and the difference matters to the player: one is an
                        // instruction, the other is an explanation. A unit that moved up and stopped an inch
                        // short must not just watch the entry disappear with no account of why.
                        string transportName = withinReach[0].GetValue().Name;
                        invalidOptions.Add(new StringSelectionRequest.InvalidOption(offer.RuleName,
                            context.HasMoved
                                ? $"Not in contact with {transportName}, and the move is spent."
                                : $"Move into contact with {transportName} first."));
                        Describe(offer);
                    }
                    continue;
                }

                // #197 Teleport — a book-listed rule (not engine-internal like Disembark/Embark) whose effect
                // is a placement, so it routes to TeleportStage rather than the token-op resolver. Available
                // "before attacking": gated on not-having-attacked here (its once-per-activation is enforced by
                // the ability's own cost). The offer is stashed like a generic custom action so TeleportStage
                // can resolve it to pay that cost. Fully layered - does not consume the move.
                if (offer.Ability.Effect is Effect.Teleport)
                {
                    if (!context.HasAttacked && !outcomes.ContainsKey(offer.RuleName))
                    {
                        AbilityOffer teleportOffer = offer;
                        validOptions.Add(offer.RuleName);
                        Describe(offer);
                        outcomes.Add(offer.RuleName, () =>
                        {
                            context.SetPendingCustomAction(teleportOffer);
                            return ToTeleport.Activate(context);
                        });
                    }
                    continue;
                }

                // #197 P10 Storm of X - a rolled multi-target hit burst. Routed to StormStage (like Teleport)
                // so its decisive pool roll, per-success target picks, and looping hit batches run as real
                // child pipelines. Detected by effect type (four rule-name variants share it). Available
                // "before attacking"; its once-per-game gate is the ability's own cost. Fully layered.
                if (offer.Ability.Effect is Effect.StormOfHits)
                {
                    if (!context.HasAttacked && !outcomes.ContainsKey(offer.RuleName))
                    {
                        AbilityOffer stormOffer = offer;
                        validOptions.Add(offer.RuleName);
                        Describe(offer);
                        outcomes.Add(offer.RuleName, () =>
                        {
                            context.SetPendingCustomAction(stormOffer);
                            return ToStorm.Activate(context);
                        });
                    }
                    continue;
                }

                bool collides = offer.RuleName == MOVEMENT_CHOICE_NAME
                    || offer.RuleName == CHARGE_CHOICE_NAME
                    || offer.RuleName == SHOOT_CHOICE_NAME
                    || (isCaster && offer.RuleName == CAST_CHOICE_NAME)
                    || offer.RuleName == PASS_CHOICE_NAME
                    || outcomes.ContainsKey(offer.RuleName);

                if (collides)
                {
                    GameContext.Log($"Custom action '{offer.RuleName}' collides with an existing action " +
                        $"name and was skipped.");
                    continue;
                }

                AbilityOffer capturedOffer = offer;
                validOptions.Add(offer.RuleName);
                Describe(offer);
                outcomes.Add(offer.RuleName, () =>
                {
                    context.SetPendingCustomAction(capturedOffer);
                    return ToCustomAction.Activate(context);
                });
            }

            // "Before attacking" activated abilities (Piercing Spotter, Regeneration Buff, Precision Fighting
            // Mark, Mend, Breath Attack, ...): authored at Activation_OnBeforeAttackAction, each surfaces as
            // its OWN menu action - like Cast - so it can be used even when the unit cannot attack anything.
            // "Before attacking" means the window closes once the unit attacks: gated on !HasAttacked here
            // (moving does NOT close it). Only offered when the ability has enough eligible targets to fire
            // (a "pick an enemy" ability with no enemy in range isn't shown). Routes to
            // BeforeAttackActionStage, which resolves the one chosen ability and loops back here WITHOUT
            // setting HasMoved/HasAttacked (layered), so a used ability drops off via its own once-per-X cost.
            if (!context.HasAttacked && !compelledToAttackNow)
            {
                IReadOnlyList<AbilityOffer> beforeAttackOffers = GameContext.RuleEvaluator
                    .GatherOffers(new BeforeAttackActionContext(context.ActivatingUnit.GetValue()));

                foreach (AbilityOffer offer in beforeAttackOffers)
                {
                    if (lastStand && ExtraActions.PicksATarget(offer)) continue;

                    if (AbilityTargeting.EligibleTargets(context.ActivatingUnit, offer.Ability.TargetSelector,
                            GameContext).Count < offer.Ability.TargetSelector.MinCount)
                    {
                        continue;
                    }

                    bool collides = offer.RuleName == MOVEMENT_CHOICE_NAME
                        || offer.RuleName == CHARGE_CHOICE_NAME
                        || offer.RuleName == SHOOT_CHOICE_NAME
                        || (isCaster && offer.RuleName == CAST_CHOICE_NAME)
                        || offer.RuleName == PASS_CHOICE_NAME
                        || outcomes.ContainsKey(offer.RuleName);

                    if (collides)
                    {
                        GameContext.Log($"Before-attack ability '{offer.RuleName}' collides with an existing " +
                            "action name and was skipped.");
                        continue;
                    }

                    AbilityOffer capturedOffer = offer;
                    validOptions.Add(offer.RuleName);
                    Describe(offer);
                    outcomes.Add(offer.RuleName, () =>
                    {
                        context.SetPendingCustomAction(capturedOffer);
                        return ToBeforeAttackAction.Activate(context);
                    });
                }
            }

            // If no real action survived the gating above, the only thing left would be Pass — there's no
            // decision to make, so end the activation instead of prompting with a lone Pass option. (Custom
            // actions like Embark are gathered with AvailableWhen=Always but gated above, so this can't be
            // decided up front from the raw offer count.)
            // Star Quest hero actions: Rest, a Skill, an extra action (3 power in v2.1.0), the class feature.
            if (QuestActions.IsQuestGame(GameContext) && context.ActivatingUnit.GetValue() is { IsQuestHero: true } questHero)
            {
                void AddQuest(string option, string description)
                {
                    if (outcomes.ContainsKey(option)) return;
                    validOptions.Add(option);
                    optionDescriptions[option] = description;
                    outcomes.Add(option, () =>
                    {
                        context.PendingQuestAction = option;
                        return ToQuestAction.Activate(context);
                    });
                }

                int maxPower = QuestActions.Sheet(questHero)?.Power ?? questHero.QuestPower;
                // #418: the prices on these buttons are this Quest system's, read from its profile, so the
                // label and the spend always read the same number. (Both books charge 3 at v2.1.0; the archived
                // AoF: Quest v2.0.1 charged 2, which is why the seam exists.)
                FDG.Rules.Dispatch.QuestRulesProfile questRules =
                    FDG.Rules.Dispatch.QuestRulesProfile.For(GameContext);
                bool fresh = !context.HasMoved && !context.HasAttacked && !context.IrreversibleActionTaken
                    && context.QuestSkillsUsed == 0;
                if (QuestActions.AvailableFeat(GameContext, questHero) is { } feat)
                    AddQuest(FDG.Quest.QuestItemSkin.SkinText(GameContext.Settings.GameSystem, feat.Name) + QuestActions.FeatSuffix,
                        "Class feature, free: " + FDG.Quest.QuestItemSkin.SkinText(GameContext.Settings.GameSystem, feat.Description));
                if (fresh)
                    AddQuest(QuestActions.RestOption,
                        $"Restore all power ({questHero.QuestPower}/{maxPower}). The hero stays idle for the rest of its activation.");
                // QA 9.16: "any one action plus one Skill action (in any order)" - standing still is the
                // hero's action, and it must not end the activation while the Skill action is unused.
                // Offered only then; with the skill already used, Pass does the same job.
                if (!context.HasMoved && !context.HasAttacked && context.QuestSkillsUsed < 1)
                    AddQuest(QuestActions.HoldWithoutShootingOption,
                        "Stay in place and fire nothing. The hero can still use its Skill action.");
                if (context.QuestSkillsUsed < 1)
                    AddQuest(QuestActions.SkillOption, $"Use a skill: Discover a search token, Push, Scurry, revive a hero, a class skill, or an item. Power: {questHero.QuestPower}/{maxPower}.");
                // Star Quest free actions (Surge Charge, Surge Shot, Sweeping / Relentless Attack, Volley, Stalker's Flurry).
                if (QuestFlags.FreeAction(GameContext, questHero) is { } freeAction)
                    AddQuest(QuestActions.FreeActionOption, $"Free: take another action now - {freeAction}.");
                if (!context.QuestExtraUsed)
                {
                    if (context.HasMoved || context.HasAttacked)
                        AddQuest(questRules.ExtraActionOption,
                            $"Spend {questRules.ExtraActionPower} power to take another action this "
                            + $"activation ({questHero.QuestPower} power).");
                    if (context.QuestSkillsUsed >= 1)
                        AddQuest(questRules.ExtraSkillOption,
                            $"Spend {questRules.ExtraActionPower} power to use another skill "
                            + $"({questHero.QuestPower} power).");
                }
            }

            AddExtraActionOptions(context, validOptions, invalidOptions, outcomes, optionDescriptions,
                canMove, canShoot, canPass, cantPassReason, compelledToAttackNow);

            // Command Points - Push Forward / Sweeping Move: on a fresh activation's menu, only when the player can
            // use them (their doctrine, the CP). Picking one spends it and moves with the bonus.
            if (context.ExtraAction == null && !context.HasMoved && !context.HasAttacked
                && !QuestActions.IsQuestGame(GameContext))
            {
                UnitData cpUnit = context.ActivatingUnit.GetValue();
                foreach (var (option, stratagem, text) in CommandPoints.MoveOptions(GameContext, cpUnit, canMove,
                             canMove && canCharge && ChargeContactRules.CanFightInMelee(cpUnit)))
                {
                    if (outcomes.ContainsKey(option)) continue;
                    // "has just been activated, but that hasn't done anything yet".
                    if (stratagem == CommandPoints.StrategicRelocation && context.IrreversibleActionTaken) continue;
                    validOptions.Add(option);
                    optionDescriptions[option] = text;
                    if (stratagem == CommandPoints.TacticalRetreat)
                    {
                        outcomes.Add(option, async () =>
                        {
                            await CommandPoints.TakeTacticalRetreat(GameContext, cpUnit);
                            context.MarkIrreversibleAction();
                            await Enter(context);
                        });
                        continue;
                    }
                    if (stratagem == CommandPoints.SupremeCaster)
                    {
                        outcomes.Add(option, async () =>
                        {
                            await CommandPoints.TakeSupremeCaster(GameContext, cpUnit);
                            await Enter(context);
                        });
                        continue;
                    }
                    if (stratagem == CommandPoints.StrategicRelocation || stratagem == CommandPoints.CoordinatedMove)
                    {
                        outcomes.Add(option, async () =>
                        {
                            bool used = stratagem == CommandPoints.StrategicRelocation
                                ? await CommandPoints.TakeStrategicRelocation(GameContext, cpUnit)
                                : await CommandPoints.TakeCoordinatedMove(GameContext, cpUnit);
                            if (used) context.MarkIrreversibleAction();
                            await Enter(context);
                        });
                        continue;
                    }
                    outcomes.Add(option, () =>
                    {
                        if (!CommandPoints.TakeMoveOption(GameContext, cpUnit, stratagem)) return Enter(context);
                        context.ExtraAction = stratagem;
                        return ToMovement.Activate(context);
                    });
                }
            }

            // City Fighting - Thrown Objects / Buildings on Fire: "instead of shooting their weapons". Taking one is the
            // unit's attack for the activation; the menu then comes back (move first, if it hasn't).
            foreach ((string cityOption, string cityText) in CityFighting.ActionOptions(GameContext, context))
            {
                if (outcomes.ContainsKey(cityOption)) continue;
                validOptions.Add(cityOption);
                optionDescriptions[cityOption] = cityText;
                outcomes.Add(cityOption, async () =>
                {
                    UnitData cityUnit = context.ActivatingUnit.GetValue();
                    bool done = cityOption == CityFighting.ThrowOption
                        ? await CityFighting.Throw(GameContext, cityUnit)
                        : await CityFighting.SetOnFire(GameContext, cityUnit);
                    if (done)
                    {
                        context.RegisterAttackedFinished();
                        context.MarkIrreversibleAction();
                    }
                    await Enter(context);
                });
            }

            // Meat Grinder - Respawning: "Players may also voluntarily destroy any of their units that have half or less of
            // their total size or Tough value left when they are activated." On a fresh activation only.
            if (!context.HasMoved && !context.HasAttacked && !context.IrreversibleActionTaken
                && context.ActivatingUnit.GetValue() is { } grinderUnit
                && FDG.Missions.MeatGrinder.CanWithdraw(GameContext, grinderUnit)
                && !outcomes.ContainsKey(FDG.Missions.MeatGrinder.WithdrawOption))
            {
                validOptions.Add(FDG.Missions.MeatGrinder.WithdrawOption);
                optionDescriptions[FDG.Missions.MeatGrinder.WithdrawOption] = FDG.Missions.MeatGrinder.WithdrawText(GameContext, grinderUnit);
                outcomes.Add(FDG.Missions.MeatGrinder.WithdrawOption, async () =>
                {
                    await FDG.Missions.MeatGrinder.Withdraw(GameContext, grinderUnit);
                    await ToReconcileEndOfActivation.Activate(context);
                });
            }

            // Kai, 2026-11-08: a unit whose ONLY legal action is Pass shows a Pass button rather than skipping
            // silently, so the player sees the activation happen and can read why nothing else was offered.
            // Only on a pristine activation - once the unit has moved or attacked, an empty menu means the
            // activation is spent and ends as before, so no extra click is added to every ordinary turn.
            bool pristineActivation = !context.HasMoved && !context.HasAttacked && !context.IrreversibleActionTaken;
            if (validOptions.Count == 0 && canPass && pristineActivation)
            {
                GameContext.Log($"{context.ActivatingUnit.GetValue().Name} can only Pass. " +
                    string.Join(" ", invalidOptions.Select(option => $"[{option.Option}: {option.Reason}]")));
                optionDescriptions[PASS_CHOICE_NAME] = invalidOptions.Count > 0
                    ? "This unit's only legal action. " + string.Join(" ",
                        invalidOptions.Select(option => $"{option.Option}: {Sentence(option.Reason)}"))
                    : "This unit's only legal action.";
            }
            else if (validOptions.Count == 0)
            {
                // #401: say WHY - a silent pass reads as the AI idling, and the reasons are already in hand.
                GameContext.Log($"No actions available for {context.ActivatingUnit.GetValue().Name} - passing. " +
                    string.Join(" ", invalidOptions.Select(option => $"[{option.Option}: {option.Reason}]")));
                await ToReconcileEndOfActivation.Activate(context);
                return;
            }

            //Add pass option.
            if(canPass)
            {
                validOptions.Add(PASS_CHOICE_NAME);
                outcomes.Add(PASS_CHOICE_NAME, () => { RestIfIdle(context); return ToReconcileEndOfActivation.Activate(context); });
            }
            else
            {
                invalidOptions.Add(new StringSelectionRequest.InvalidOption(PASS_CHOICE_NAME, cantPassReason));
            }

            // #248: while the activation is pristine, the menu is cancellable — a null reply un-picks the
            // unit and returns to unit selection. Deliberately NOT a listed option: the AI resolvers and
            // the CLI EOF default only ever pick real options, so an automated player can never loop the
            // turn by backing out forever.
            bool canBackOut = !context.HasMoved && !context.HasAttacked && !context.IrreversibleActionTaken;

            ChooseActionRequest request = new ChooseActionRequest(context.ActivatingPlayer(),
                context.ActivatingUnit.GetValue().ID, validOptions, invalidOptions,
                optionDescriptions: optionDescriptions.Count > 0 ? optionDescriptions : null,
                allowCancel: canBackOut, displayName: "Choosing an Action",
                optionDescriptionRules: optionDescriptionRules.Count > 0 ? optionDescriptionRules : null);

            string choice = await GameContext.PlayerRequester.RequestDecision<ChooseActionRequest, string>(request);

            if (choice == null)
            {
                if (!canBackOut)
                {
                    throw new ArgumentException(
                        "Choose Action received a cancel reply, but the activation was not cancellable.");
                }

                GameContext.Log($"{context.ActivatingUnit.GetValue().Name}: activation backed out - " +
                    "choose a unit to activate.");
                await ToBackOut.Activate(context);
                return;
            }

            if(outcomes.ContainsKey(choice) == false)
            {
                throw new ArgumentException($"Request option was {choice}, but that wasn't an option.");
            }

            await outcomes[choice].Invoke();
        }


        // ---- Extra Actions (Advanced Rulebooks 3.6.0) ------------------------------------------------------

        /// <summary>
        /// A Shaken unit's choice: Pass (idle and recover - the normal rule), or one of the Extra Actions the
        /// book lets a Shaken unit take. True when an Extra Action took over the activation's routing.
        /// </summary>
        private async Task<bool> OfferShakenExtraActions(IUnitActionContext context)
        {
            UnitData unit = context.ActivatingUnit.GetValue();
            if (QuestActions.IsQuestGame(GameContext) || AircraftRules.IsAircraft(unit)) return false;

            var options = new List<string>();
            var descriptions = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (string name in new[] { ExtraActions.LastStand, ExtraActions.HunkerDown, ExtraActions.DefensiveStance })
            {
                if (!ExtraActions.IsOn(GameContext, ExtraActions.FlagOf(name))) continue;
                options.Add(name);
                descriptions[name] = ExtraActions.Describe(name);
            }
            if (options.Count == 0) return false;

            // Pass first: it is the ordinary rule, and the default a front end with no answer falls back to.
            options.Insert(0, PASS_CHOICE_NAME);
            descriptions[PASS_CHOICE_NAME] = "Stay idle this activation and recover from Shaken.";

            string choice = await GameContext.PlayerRequester.RequestDecision<ChooseActionRequest, string>(
                new ChooseActionRequest(context.ActivatingPlayer(), unit.ID, options,
                    new List<StringSelectionRequest.InvalidOption>(), optionDescriptions: descriptions,
                    allowCancel: false, displayName: $"{unit.Name} is Shaken"));

            if (choice == null || choice == PASS_CHOICE_NAME || !options.Contains(choice)) return false;

            unit.Tokens.RemoveTokens(TokenType.Shaken);
            context.ExtraAction = choice;
            context.ClearStartedActivationShaken();

            switch (choice)
            {
                case ExtraActions.LastStand:
                    ExtraActions.Mark(unit, TokenType.LastStand);
                    // Shaken is already gone - the activation can no longer be handed back.
                    context.MarkIrreversibleAction();
                    await GameContext.Announce($"{unit.Name} makes a Last Stand!", ShakenRecoveryBannerColor, EBannerTier.Toast);
                    return false; // the regular menu follows, with the Last Stand penalties on
                case ExtraActions.HunkerDown:
                    ExtraActions.Mark(unit, TokenType.HunkerDown);
                    break;
                case ExtraActions.DefensiveStance:
                    ExtraActions.Mark(unit, TokenType.DefensiveStance);
                    break;
            }

            await GameContext.Announce($"{unit.Name} recovers and takes a {choice}.", ShakenRecoveryBannerColor, EBannerTier.Toast);
            await ToReconcileEndOfActivation.Activate(context);
            return true;
        }

        /// <summary>
        /// The Extra Actions on a pristine activation's menu, each a declaration made before anything else
        /// happens. Last Stand is not here: an unshaken unit gains nothing from it, so it is only offered to
        /// Shaken units (<see cref="OfferShakenExtraActions"/>).
        /// </summary>
        private void AddExtraActionOptions(IUnitActionContext context, List<string> validOptions,
            List<StringSelectionRequest.InvalidOption> invalidOptions, Dictionary<string, Func<Task>> outcomes,
            Dictionary<string, string> descriptions, bool canMove, bool canShoot, bool canPass,
            string? cantPassReason, bool compelledToAttack)
        {
            if (!ExtraActions.AnyOn(GameContext) || QuestActions.IsQuestGame(GameContext)) return;
            if (context.ExtraAction != null || context.HasMoved || context.HasAttacked
                || context.IrreversibleActionTaken || compelledToAttack) return;

            UnitData unit = context.ActivatingUnit.GetValue();
            if (TransportUtilities.IsEmbarked(unit) || ExtraActions.InLastStand(unit)) return;

            void Add(string name, bool valid, string? reason, Func<Task> outcome)
            {
                if (!ExtraActions.IsOn(GameContext, ExtraActions.FlagOf(name)) || outcomes.ContainsKey(name)) return;
                descriptions[name] = ExtraActions.Describe(name);
                if (valid)
                {
                    validOptions.Add(name);
                    outcomes.Add(name, outcome);
                }
                else
                {
                    invalidOptions.Add(new StringSelectionRequest.InvalidOption(name, reason ?? "Not available."));
                }
            }

            // The idle actions hold still all activation, so they are barred exactly where Pass is (an Aircraft
            // must fly; a unit within 1" of an enemy must charge).
            async Task Idle(string name, TokenType token)
            {
                context.ExtraAction = name;
                ExtraActions.Mark(unit, token);
                GameContext.Log($"{unit.Name} uses {name}.");
                await GameContext.Announce($"{unit.Name}: {name}", tier: EBannerTier.Toast);
                await ToReconcileEndOfActivation.Activate(context);
            }

            Add(ExtraActions.HunkerDown, canPass, cantPassReason, () => Idle(ExtraActions.HunkerDown, TokenType.HunkerDown));
            Add(ExtraActions.DefensiveStance, canPass, cantPassReason, () => Idle(ExtraActions.DefensiveStance, TokenType.DefensiveStance));

            Task Shoot(string name, TokenType token)
            {
                context.ExtraAction = name;
                ExtraActions.Mark(unit, token);
                GameContext.Log($"{unit.Name} uses {name}.");
                return ToShoot.Activate(context);
            }

            Add(ExtraActions.FocusedFire, canShoot, "Nothing to shoot at.", () => Shoot(ExtraActions.FocusedFire, TokenType.FocusedFire));

            HashSet<UnitID> heavyTargets = HeavyChargeCandidates(context);
            bool canHeavyCharge = canMove && heavyTargets.Count > 0 && ChargeContactRules.CanFightInMelee(unit);
            Add(ExtraActions.HeavyCharge, canHeavyCharge,
                !canMove ? "Can't move." : !ChargeContactRules.CanFightInMelee(unit) ? "Nothing to fight in melee with."
                    : "No enemy 3\" to 6\" away.",
                () =>
                {
                    context.ExtraAction = ExtraActions.HeavyCharge;
                    context.HeavyChargeTargets = heavyTargets;
                    ExtraActions.Mark(unit, TokenType.HeavyCharge);
                    GameContext.Log($"{unit.Name} declares a Heavy Charge.");
                    return ToMovement.Activate(context);
                });

            Add(ExtraActions.StealthMove, canMove, "Can't move.", () =>
            {
                context.ExtraAction = ExtraActions.StealthMove;
                ExtraActions.Mark(unit, TokenType.StealthMove);
                GameContext.Log($"{unit.Name} uses a Stealth Move.");
                return ToMovement.Activate(context);
            });

            Add(ExtraActions.CoveringFire, canShoot, "Nothing to shoot at.", () => Shoot(ExtraActions.CoveringFire, TokenType.CoveringFire));

            bool hasGuns = unit.GetRangedWeapons().Count > 0;
            Add(ExtraActions.Overwatch, canPass && hasGuns, !hasGuns ? "No ranged weapons." : cantPassReason,
                () => Idle(ExtraActions.Overwatch, TokenType.Overwatch));
        }

        /// <summary>The enemies a Heavy Charge may be declared against: chargeable, and 3" to 6" away.</summary>
        private HashSet<UnitID> HeavyChargeCandidates(IUnitActionContext context)
        {
            var result = new HashSet<UnitID>();
            UnitData unit = context.ActivatingUnit.GetValue();
            PlayerID me = context.ActivatingPlayer();
            ITeam? myTeam = GameContext.TableState.Teams.Objects.FirstOrDefault(t => t.IsPlayerOnTeam(me));
            foreach (IUnit enemy in GameContext.TableState.Units.Objects)
            {
                if (!enemy.GetIsAlive() || !enemy.GetIsOnBattlefield()) continue;
                if (enemy.PlayerID.Equals(me) || (myTeam != null && myTeam.IsPlayerOnTeam(enemy.PlayerID))) continue;
                if (AircraftRules.IsAircraft(enemy)) continue;
                if (TransportUtilities.IsEmbarked(enemy)) continue;
                float distance = UnitCompareUtilities.MinDistanceBetweenUnits(unit, enemy, out _, out _, includeVertical: false);
                if (distance >= ExtraActions.HeavyChargeMinInches - 0.001f && distance <= ExtraActions.HeavyChargeMaxInches + 0.001f
                    && enemy is UnitData data)
                {
                    result.Add(data.ID);
                }
            }
            return result;
        }

        /// <summary>Unit Psychology - Suppression: staying idle for the whole activation is the Rest action.</summary>
        private void RestIfIdle(IUnitActionContext context)
        {
            if (!context.HasMoved && !context.HasAttacked && !context.IrreversibleActionTaken)
                UnitPsychology.Rested(GameContext, context.ActivatingUnit.GetValue());
        }

        private static bool HasRangedWeapon(IUnitActionContext context) =>
            context.ActivatingUnit.GetValue().Models.Any(m => m.GetIsAlive() && m.Weapons.Any(w => w.IsRanged()));

        private bool InContactWithHeavyChargeTarget(IUnitActionContext context)
        {
            if (context.HeavyChargeTargets == null) return false;
            UnitData unit = context.ActivatingUnit.GetValue();
            return GameContext.TableState.Units.Objects.OfType<UnitData>()
                .Any(enemy => context.HeavyChargeTargets.Contains(enemy.ID) && enemy.GetIsAlive()
                    && SolidBuildings.InMeleeRange(unit, enemy, GameContext.TableState.Terrain.Objects.ToList()));
        }

        /// <summary>
        /// A declaration whose action never happened is withdrawn: Focused Fire or Covering Fire backed out of
        /// before a shot, a Stealth Move or Heavy Charge whose move was abandoned at the path prompt.
        /// </summary>
        private void RevertAbandonedExtraAction(IUnitActionContext context)
        {
            UnitData unit = context.ActivatingUnit.GetValue();
            // Command Points: a Push Forward / Sweeping Move whose move never happened gives its CP back.
            if (context.ExtraAction is CommandPoints.PushForward or CommandPoints.SweepingMove or CommandPoints.RushObjective
                && !context.HasMoved)
            {
                CommandPoints.RefundMoveOption(GameContext, unit);
                context.ExtraAction = null;
                return;
            }
            TokenType? token = context.ExtraAction switch
            {
                ExtraActions.FocusedFire when !context.HasAttacked => TokenType.FocusedFire,
                ExtraActions.CoveringFire when !context.HasAttacked => TokenType.CoveringFire,
                ExtraActions.StealthMove when !context.HasMoved => TokenType.StealthMove,
                ExtraActions.HeavyCharge when !context.HasMoved => TokenType.HeavyCharge,
                _ => null,
            };
            if (token is not { } type) return;
            if (unit.Tokens.HasToken(type)) unit.Tokens.RemoveTokens(type);
            GameContext.Log($"{unit.Name}: {context.ExtraAction} withdrawn.");
            context.ExtraAction = null;
            context.HeavyChargeTargets = null;
        }

        /// <summary>
        /// #369 — the rules <paramref name="offer"/>'s effect names, paired with their own descriptions, for
        /// the ones that actually appear in <paramref name="descriptionText"/>. A referenced rule the text
        /// does not spell out has nowhere on screen to be underlined, and one with no definition in the
        /// registry cannot be explained, so both are dropped rather than shipped as a dead entry.
        /// <para>An undocumented but REGISTERED rule is kept: the front ends already say "this rule is not
        /// enforced" for one of those, which is worth knowing at the moment of the choice.</para>
        /// </summary>
        private List<StringSelectionRequest.OptionRule> ReferencedRules(AbilityOffer offer,
            string descriptionText)
        {
            List<StringSelectionRequest.OptionRule> rules =
                new List<StringSelectionRequest.OptionRule>();

            IRuleResolver? resolver = GameContext.RuleEvaluator.RuleResolver;
            if (resolver == null)
            {
                return rules;
            }

            foreach (string name in EffectRuleReferences.NamesIn(offer.Ability.Effect))
            {
                if (!descriptionText.Contains(name, StringComparison.Ordinal)) continue;
                if (!resolver.TryResolve(name, out ResolvedRule resolved)) continue;

                string? text = string.IsNullOrWhiteSpace(resolved.Definition.Description)
                    ? null
                    : resolved.Definition.Description;
                rules.Add(new StringSelectionRequest.OptionRule(name, text));
            }

            return rules;
        }

        private bool GetCanMove(IUnitActionContext context, out string reasonIfCant)
        {
            if (TransportUtilities.IsEmbarked(context.ActivatingUnit.GetValue()))
            {
                reasonIfCant = "Embarked; disembark first.";
                return false;
            }

            // Battlefield Effects - Random Events, Low Supplies: "can't shoot any of their weapons until the end of the mission".
            if (context.ActivatingUnit.GetValue().Tokens.HasToken(Rules.Foundation.TokenType.LowSupplies))
            {
                reasonIfCant = "Low Supplies (random event) - it can't shoot for the rest of the mission.";
                return false;
            }

            if (context.HasMoved == true)
            {
                reasonIfCant = $"{context.ActivatingUnit.GetValue().Name} has already moved.";
                return false;
            }

            if (context.HasAttacked == true)
            {
                reasonIfCant = $"{context.ActivatingUnit.GetValue().Name} has already attacked.";
                return false;
            }

            bool canMoveFromUnit = context.ActivatingUnit.GetValue().GetMobility(out _, out _);

            if (canMoveFromUnit == false)
            {
                reasonIfCant = $"{context.ActivatingUnit.GetValue().Name} is immobile.";

                return false;
            }

            reasonIfCant = null;
            return true;
        }

        private bool GetCanCharge(IUnitActionContext context, out string reasonIfCant)
        {
            if (context.QuestHeldWithoutShooting)
            {
                reasonIfCant = $"{context.ActivatingUnit.GetValue().Name} used its action to Hold.";
                return false;
            }

            if (TransportUtilities.IsEmbarked(context.ActivatingUnit.GetValue()))
            {
                reasonIfCant = "Embarked; disembark first.";
                return false;
            }

            // #029: an Aircraft that flew off the table this activation is out of play — no charging from limbo.
            if (context.ActivatingUnit.GetValue().Tokens.HasToken(Rules.Foundation.TokenType.OffTableFromForcedMove))
            {
                reasonIfCant = "Flew off the table - it redeploys from an edge next round.";
                return false;
            }

            if (context.HasAttacked)
            {
                reasonIfCant = "Has already attacked.";
                return false;
            }

            // #355: a melee weapon is one reason to charge; a rule that fires on charge contact is the
            // other. Impact(X) / Heavy Impact(X) / Ravage(X) are the charge itself, not a weapon - and 138
            // corpus units (every APC, tank and speeder) carry one with no melee weapon at all, so gating on
            // weapons alone made those rules unreachable. Nothing to swing and nothing to trigger is still
            // no charge.
            if (!Rules.Dispatch.ChargeContactRules.CanFightInMelee(context.ActivatingUnit.GetValue()))
            {
                reasonIfCant = $"{context.ActivatingUnit.GetValue().Name} has no melee weapons " +
                    "and nothing that triggers on charging.";
                return false;
            }

            PlayerID attackingPlayer = context.ActivatingPlayer();
            TeamData? playerTeam = GameContext.GameDataStore().GetAllValues<TeamData>()
                .FirstOrDefault(t => t.IsPlayerOnTeam(attackingPlayer));
            IReadOnlyList<PlayerID> alliedPlayers = playerTeam != null
                ? playerTeam.Players
                : new List<PlayerID> { attackingPlayer };

            // #022: melee range is the 2"-horizontal AND 4"-vertical cylinder (MeleeRangeUtilities),
            // not the horizontal half alone — so Charge grays out exactly when no enemy unit could be
            // selected as a defender, keeping this gate consistent with ChooseMeleeDefenderStage.
            // #029: an Aircraft can't be charged, so it isn't a valid charge target — exclude it here so Charge
            // grays out when the only in-range enemies are Aircraft (consistent with ChooseMeleeDefenderStage).
            bool anyInRange = GameContext.GameDataStore().GetAllValues<ArmyData>()
                .Where(a => !alliedPlayers.Contains(a.PlayerID))
                .SelectMany(a => a.UnitBindings)
                .Where(enemyUnit => !Rules.Dispatch.AircraftRules.IsAircraft(enemyUnit.GetValue()))
                .Where(enemyUnit => !QuestFlags.CannotBeTargeted(GameContext.TableState.Progress.Quest, enemyUnit.GetValue(), context.ActivatingUnit.GetValue()))
                .Any(enemyUnit => SolidBuildings.InMeleeRange(
                    context.ActivatingUnit.GetValue(), enemyUnit.GetValue(), GameContext.TableState.Terrain.Objects.ToList()));

            if (!anyInRange)
            {
                reasonIfCant = "No enemies within melee range.";
                return false;
            }

            reasonIfCant = null;
            return true;
        }

        // #390 — the shoot half of the #206 proximity obligation (see the menu-assembly call site for the
        // rationale). Public + static like GetCanPass so the same test fixture drives both gates against the
        // same geometry: they must agree about when the obligation binds, or a unit could be told "must
        // charge" by one gate while the other still offers the shot that forfeits it. canCharge is passed in
        // rather than re-derived because charge availability is the caller's composite answer (weapons,
        // restrictions, aircraft) - the obligation only binds when the charge it protects is actually offered.
        public static bool ShootWouldForfeitObligatedCharge(IGameContext gameContext,
            IUnitActionContext context, bool canCharge)
        {
            return canCharge && ForcedChargeUtilities.AnyEnemyWithinStandoff(
                gameContext, context.ActivatingPlayer(), context.ActivatingUnit.GetValue());
        }

        public static bool GetCanPass(IGameContext gameContext, IUnitActionContext context, out string reasonIfCant)
        {
            //A unit that has already attacked has followed through on the engage obligation — the flow loops
            //back here after the melee (layered actions may remain), and the proximity gate below must not
            //re-fire. Without this, a caster that charged into contact would be locked out of Pass AFTER
            //winning its melee, forced to Cast until its spell tokens ran dry before the zero-options fallback.
            if (context.HasAttacked)
            {
                reasonIfCant = null;
                return true;
            }

            //#206 — forced-charge is a PROXIMITY obligation, not a distance-moved one, and it is enforced here
            //rather than at move time (the movement validator no longer rejects ending in the standoff band).
            //A unit standing within ENEMY_STANDOFF_DISTANCE_INCHES (base-to-base) of an enemy can't idle in its
            //face: Pass is gated so it must Charge (or reposition, e.g. Teleport, then re-evaluate). The "can
            //charge" band is wider (melee range, 2"), so a unit at 1"-2" may Charge but is NOT forced — it may
            //still Pass. Teleporting out past the standoff restores Pass; teleporting but staying inside it does
            //not. Measured over living models only, against non-allied units.
            IUnit unit = context.ActivatingUnit.GetValue();

            //#029 — an Aircraft MUST make its forced Advance every activation, so it can't Pass without moving.
            //On a fresh activation the only offered action is Move; Pass only becomes available once the forced
            //move is done (after which it may decline to shoot). HasAttacked already short-circuited above, so a
            //unit reaching here that has attacked has necessarily moved - this only gates the pristine aircraft.
            if (!context.HasMoved && AircraftRules.IsAircraft(unit))
            {
                reasonIfCant = "Aircraft must Advance - it cannot pass without moving.";
                return false;
            }

            //#334: the predicate itself lives in ForcedChargeUtilities so the movement resolvers can show the
            //player this obligation WHILE the move is being aimed, measuring exactly what this gate measures.
            if (ForcedChargeUtilities.AnyEnemyWithinStandoff(gameContext, context.ActivatingPlayer(), unit))
            {
                reasonIfCant = "Within 1\" of an enemy - must charge (or reposition) rather than stand idle.";
                return false;
            }

            reasonIfCant = null;
            return true;
        }

        // #033 — true when the caster's army has at least one spell it can currently CAST: affordable AND
        // with a legal target (range/LoS/affinity). The target check matters — offering Cast for a spell
        // with no target would loop forever under a deterministic resolver (pick Cast -> no target -> back),
        // the same reason GetCanShoot gates on HasAnyFireableTarget.
        private bool GetCanCast(IUnitActionContext context, out string reasonIfCant)
        {
            IUnit unit = context.ActivatingUnit.GetValue();

            // #234 — shooting or melee closes the casting window for the rest of the activation. HasAttacked
            // covers both (ShootStage and MeleeStage are its only setters).
            if (context.HasAttacked)
            {
                reasonIfCant = "Has already attacked.";
                return false;
            }

            // #419 — Caster(X) was "at any point before attacking" (GF 3.5.1 / Quest 2.0.1) and is now "ONCE
            // PER ACTIVATION, before attacking" in every current book (GF, AoF and AoFS 3.6.0, both Quest
            // systems 2.1.0). Several spells may be tried inside the one window; moving out of it ends it.
            // See IUnitActionContext.CastingWindowClosed for exactly what closes it and why.
            if (context.CastingWindowClosed)
            {
                reasonIfCant = "Casting is once per activation, and this unit's window has closed.";
                return false;
            }

            // Advanced Casting: a caster that suffered a backlash "can't cast any more spells until the end of the round".
            if (AdvancedCasting.IsBacklashed(GameContext, unit))
            {
                reasonIfCant = AdvancedCasting.BacklashedReason;
                return false;
            }

            if (TransportUtilities.IsEmbarked(unit))
            {
                reasonIfCant = "Embarked; disembark first.";
                return false;
            }

            // The purse (own tokens + nearby friendly Spell Accumulators), so the Cast action is offered
            // whenever the unit could actually pay - CastSpellStage's picker prices spells the same way.
            PlayerID player = context.ActivatingPlayer();
            // Advanced Casting - Magic Pools: the player's pool dice instead of the unit's tokens.
            int tokens = AdvancedCasting.PoolsOn(GameContext) ? AdvancedCasting.PoolDice(GameContext.GameDataStore, player)
                : SpellPurse.Available(GameContext.TableState, GameContext.RuleEvaluator, unit)
                + CommandPoints.SupremeTokens(unit);

            ArmyData army = GameContext.GameDataStore().GetAllValues<ArmyData>()
                .FirstOrDefault(a => a.PlayerID == player);

            // Advanced Casting - Living Spells: the army's living spells and unbinds count as spells to cast.
            List<RuntimeSpell> allSpells = army == null ? new List<RuntimeSpell>()
                : army.Spells.Concat(LivingSpells.OfferSpells(GameContext, unit, player)).ToList();
            if (allSpells.Count == 0)
            {
                reasonIfCant = "No spells available.";
                return false;
            }

            // #249 — "only one try per spell": a spell already tried this activation is out of the running
            // for the rest of it. Filtered here as well as in CastSpellStage's picker because Cast must stop
            // being offered once nothing castable remains — otherwise picking it enters a stage that finds no
            // castable spell and loops straight back, the same no-progress cycle the target gate guards.
            List<RuntimeSpell> untried = allSpells
                .Where(spell => spell.Threshold > 0 && !context.HasAttemptedSpell(spell.Name))
                .ToList();

            if (untried.Count == 0)
            {
                reasonIfCant = "Every spell has been tried this activation.";
                return false;
            }

            bool anyAffordable = untried.Any(spell => spell.Threshold <= tokens);
            if (!anyAffordable)
            {
                reasonIfCant = $"Not enough spell tokens ({tokens}).";
                return false;
            }

            // Reach is judged from every origin the cast could use (#197 P23 Spell Conduit), matching the
            // picker: a spell only a relay can reach still makes Cast a real option.
            IReadOnlyList<SpellRelay.CastOrigin> origins = SpellRelay.OriginsFor(
                GameContext.TableState, GameContext.RuleEvaluator, unit);
            bool anyCastable = untried.Any(spell => spell.Threshold <= tokens
                && SpellTargeting.HasAnyEligibleTargetFromAny(GameContext, context.ActivatingUnit, player,
                    spell.Target, origins));
            if (!anyCastable)
            {
                reasonIfCant = "No spell has a target in range.";
                return false;
            }

            reasonIfCant = null;
            return true;
        }

        // Public + static like its sibling GetCanPass: the shoot gate is the whole of #197 P20's Quick
        // Shot, and a rushed unit with nothing else to do never reaches the menu (zero valid options
        // auto-pass), so there is no menu to read the answer out of.
        /// <summary>Why a unit that moved past its advance-and-shoot allowance can't shoot. Shown in the Pass
        /// button's hover and the battle report, so the distances read as a player measures them (8", not
        /// 7.999001 inches).</summary>
        public static string MovedTooFarToShoot(string unitName, float moved, float allowance) =>
            $"Moved {Inches(moved)}\" - more than the {Inches(allowance)}\" {unitName.Trim()} can move and still shoot.";

        private static string Inches(float inches) =>
            (MathF.Round(inches * 10f) / 10f).ToString("0.#", System.Globalization.CultureInfo.InvariantCulture);

        /// <summary>A reason as one sentence with one full stop - most reasons already end in one.</summary>
        public static string Sentence(string reason) => reason.TrimEnd().TrimEnd('.') + ".";

        public static bool GetCanShoot(IGameContext gameContext, IUnitActionContext context,
            out string reasonIfCant)
        {
            if (context.QuestHeldWithoutShooting)
            {
                reasonIfCant = $"{context.ActivatingUnit.GetValue().Name} used its action to Hold.";
                return false;
            }

            if (TransportUtilities.IsEmbarked(context.ActivatingUnit.GetValue()))
            {
                reasonIfCant = "Embarked; disembark first.";
                return false;
            }

            // #029: an Aircraft that flew off the table this activation is out of play — flying off skips
            // its shooting (its models sit at origin until the edge redeploy next round).
            if (context.ActivatingUnit.GetValue().Tokens.HasToken(Rules.Foundation.TokenType.OffTableFromForcedMove))
            {
                reasonIfCant = "Flew off the table - it redeploys from an edge next round.";
                return false;
            }

            // #029: an Aircraft is forced to Advance every activation, and shooting comes AFTER the move
            // ("you can't move after you shoot"). So on a fresh activation the only offered action is Move -
            // Shoot stays unavailable until the forced Advance is done. Once it has moved this gate clears and
            // the normal target/range checks below decide whether it can shoot.
            if (!context.HasMoved && Rules.Dispatch.AircraftRules.IsAircraft(context.ActivatingUnit.GetValue()))
            {
                reasonIfCant = "Aircraft must Advance before it can shoot.";
                return false;
            }

            if (context.HasAttacked)
            {
                reasonIfCant = "Has already attacked.";
                return false;
            }

            // #409 Cumbersome (OPR 3.6.0): "can't shoot when moving". Stricter than the advance-and-shoot
            // cap below, which lets an ordinary unit use its whole Advance and still fire - a Cumbersome
            // unit that has moved at all loses the shot outright. Checked here, at the action gate, so the
            // option is never offered rather than failing inside the shoot stage (#200).
            if (context.HasMoved
                && Rules.Dispatch.CumbersomeRules.CannotShootAfterMoving(
                       context.ActivatingUnit.GetValue(), gameContext.RuleEvaluator))
            {
                string? source = Rules.Dispatch.CumbersomeRules.ShootAfterMoveBlockSource(
                    context.ActivatingUnit.GetValue(), gameContext.RuleEvaluator);
                reasonIfCant = $"{source ?? "Cumbersome"} - can't shoot after moving.";
                return false;
            }

            // The advance-and-shoot cap must include the unit's movement rules (Fast/Quick/Rapid Advance/...)
            // so a unit that legally advanced past the base 6" isn't wrongly blocked from shooting.
            //
            // #290: the allowance is the one RECORDED when the move resolved, not a fresh query. Re-deriving
            // it here asks "what could this unit advance right now", which is a different question the moment
            // a one-shot (NextTrigger) granted movement rule is involved: ExecuteMoveStage spends the grant as
            // the move resolves, so a Slow unit that legally advanced 8" under a granted Rapid Advance was
            // measured against its un-granted 4" and told it had rushed. The move context is the only place
            // that knows the number the move was actually authorised against.
            //
            // Aircraft only ever Advance — a forced 30-36" straight-line move — and may shoot after it, so the
            // normal advance-and-shoot distance cap (which distinguishes Advance from Rush) doesn't apply (#029).
            bool isAircraft = Rules.Dispatch.AircraftRules.IsAircraft(context.ActivatingUnit.GetValue());
            bool overMoveShootCap = !isAircraft && context.HasMoved
                && context.MoveDistance.LessThanOrAlmostEqual(context.MoveShootAllowance) == false;

            // #197 P20 Quick Shot: "this model may shoot after using Rush actions" waives the cap outright.
            // Quick Shot MARK is the same permission bound to one enemy ("friendly units get Quick Shot
            // AGAINST it once"), so it does not waive the cap - it narrows the target list to marked units,
            // and the shot is only possible at all if one of those is fireable. markedTargetsOnly threads
            // that narrowing into the shared target-gating pipeline below, which is also what the shoot
            // STAGE runs (#200: the action gate and the stage must never disagree).
            bool markedTargetsOnly = overMoveShootCap
                && !Rules.Dispatch.ShootAfterRushRules.CanShootAfterRush(
                    context.ActivatingUnit.GetValue(), gameContext.RuleEvaluator);

            if (context.ActivatingUnit.GetValue().GetRangedWeapons().Count == 0)
            {
                reasonIfCant = $"{context.ActivatingUnit.GetValue().Name} has no ranged weapons.";
                return false;
            }

            if (!ChooseRangedAttackStage.HasAnyFireableTarget(context.ActivatingUnit, context.GameContext,
                    markedTargetsOnly))
            {
                if (markedTargetsOnly)
                {
                    reasonIfCant = MovedTooFarToShoot(context.ActivatingUnit.GetValue().Name, context.MoveDistance,
                        context.MoveShootAllowance);
                    return false;
                }
                reasonIfCant = "No enemies in range or line of sight.";
                return false;
            }

            reasonIfCant = null;
            return true;
        }

        // The action types the unit may declare, per its RestrictActions rules firing at
        // Activation_OnActionChoice — intersected across rules (two restrictions both bind). Null when no
        // rule restricts (the common case), so the menu is unchanged.
        private IReadOnlySet<EActionType>? CollectAllowedActions(IUnitActionContext context)
        {
            IUnit unit = context.ActivatingUnit.GetValue();
            IReadOnlyList<RuleOperation> ops = GameContext.RuleEvaluator.EvaluateAll(
                new ActionChoiceContext(unit), RuleParticipant.Actor(unit));

            HashSet<EActionType>? allowed = null;
            foreach (RuleOperation op in ops)
            {
                if (op is RuleOperation.RestrictActions restrict)
                {
                    HashSet<EActionType> these = new HashSet<EActionType>(restrict.Allowed);
                    allowed = allowed == null
                        ? these
                        : new HashSet<EActionType>(allowed.Where(these.Contains));
                }
            }

            return allowed;
        }
    }
}