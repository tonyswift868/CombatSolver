use super::*;
use sts2_kernel::commands::power;
use sts2_types::{Dec, PowerId};
mod beat_down;

fn regent_potion_root(with_stratagem: bool) -> BattleState {
    let deck = [
        CardId::DecisionsDecisions,
        CardId::StrikeRegent,
        CardId::StrikeRegent,
        CardId::Begone,
        CardId::Begone,
        CardId::StrikeRegent,
        CardId::StrikeRegent,
        CardId::StrikeRegent,
        CardId::StrikeRegent,
        CardId::StrikeRegent,
        CardId::StrikeRegent,
        CardId::StrikeRegent,
        CardId::StrikeRegent,
        CardId::StrikeRegent,
    ];
    let mut root = build_combat(
        CharacterId::Regent,
        &deck,
        &[],
        &[PotionId::DistilledChaos],
        &[(MonsterId::Nibbit, 6)],
        RoomType::Monster,
        "REGENT_FIVE_CHOICES",
    );
    let handles: Vec<_> = root.cards.iter().filter(|card| card.pile != PileType::Deck)
        .map(|card| card.handle).collect();
    assert_eq!(handles.len(), deck.len());
    root.player.hand.clear();
    root.player.draw.clear();
    root.player.discard.clear();
    root.player.exhaust.clear();
    root.player.play.clear();
    for (i, handle) in handles.into_iter().enumerate() {
        let pile = if i < 3 {
            root.player.draw.push(handle);
            PileType::Draw
        } else if i < 8 {
            root.player.hand.push(handle);
            PileType::Hand
        } else {
            root.player.discard.push(handle);
            PileType::Discard
        };
        root.card_mut(handle).unwrap().pile = pile;
    }
    // The player has already spent their energy this turn. The potion is free.
    root.player.energy = 0;
    let player = root.player.creature_handle;
    if with_stratagem {
        power::apply(
            &mut root, &Sts2Content, PowerId::StratagemPower, player,
            Dec::ONE, Some(player), None,
        ).unwrap();
    }
    root.invalidate_hook_cache();
    root
}

fn verify_packed_resume(root: &BattleState) -> (BattleState, Vec<String>) {
    let mut direct = root.clone();
    let mut from_pack = empty_scratch_state(root.static_ctx.clone());
    let mut local = LocalStateSlab::new(4096);
    let mut main = MainStateArena::new(8192);
    let mut bytes = Vec::new();
    pack_state(root, &mut bytes);
    let root_record = main.commit_slice(&bytes);
    let player = direct.player.creature_handle;
    let mut outcome = CombatEngine::use_potion(
        &mut direct, &Sts2Content, 0, Some(player), &mut SmallVec::new(),
    ).unwrap();
    let mut sources = Vec::new();
    while let StepOutcome::NeedsChoice(request) = outcome {
        sources.push(request.source_id.to_string());
        let original_pending = direct.pending.clone();
        pack_state(&direct, &mut bytes);
        let (slab, offset, len) = local.alloc_slice(&bytes);
        let handle = main.commit_slice(local.get(slab, offset, len));
        assert_eq!(main.get(handle), bytes);
        unsafe { unpack_state(main.get(handle), &root.static_ctx, &mut from_pack) }.unwrap();
        assert_eq!(from_pack.pending, original_pending);
        assert_eq!(from_pack, direct);
        assert_eq!(from_pack.clone().pending, original_pending);
        println!("choice={} bytes={len} frames={}", sources.last().unwrap(),
            original_pending.as_ref().unwrap().frames.len());
        let mut branch = from_pack.clone();
        let alternate = request.candidates.len() - 1;
        CombatEngine::resume_choice(&mut branch, &Sts2Content, &[alternate]).unwrap();
        assert_eq!(from_pack.pending, original_pending);
        let after_pack = CombatEngine::resume_choice(&mut from_pack, &Sts2Content, &[0]).unwrap();
        outcome = CombatEngine::resume_choice(&mut direct, &Sts2Content, &[0]).unwrap();
        assert_eq!(after_pack, outcome);
        assert_eq!(from_pack, direct);
        // Also verify overwrite of a previously pending scratch with a shorter no-choice record.
        let mut clear = branch;
        unsafe { unpack_state(main.get(root_record), &root.static_ctx, &mut clear) }.unwrap();
        assert!(clear.pending.is_none());
        assert_eq!(&clear, root);
    }
    assert_eq!(outcome, StepOutcome::CombatEnded { won: true });
    assert!(direct.pending.is_none());
    assert_eq!(direct.player.card_or_potion_effect_depth, 0);
    (direct, sources)
}

#[test]
fn pending_frames_survive_clone_two_slabs_and_resume() {
    let root = regent_potion_root(true);
    let (_, sources) = verify_packed_resume(&root);
    assert_eq!(sources, [
        "POWER.STRATAGEM_POWER",
        "CARD.DECISIONS_DECISIONS",
        "CARD.BEGONE",
        "CARD.BEGONE",
        "CARD.BEGONE",
    ]);
}

fn forced_potion_policy() -> SearchPolicy {
    SearchPolicy {
        beam_width: 32,
        max_nodes: 5_000,
        max_turns: 1,
        time_budget_ms: 10_000,
        max_degree_of_parallelism: 1,
        allow_random_cards: true,
        potion_policy: SolverPotionPolicy::Smart,
        potion_directives: vec![PotionSlotDirective {
            slot: 0,
            potion_id: PotionId::DistilledChaos,
            directive: SolverPotionDirective::Force,
        }],
        potion_hp_threshold_overrides: [(PotionId::DistilledChaos, 0)].into_iter().collect(),
        stop_at_acceptable_battle_hp_loss: false,
        use_beam_width_portfolio: false,
        ..Default::default()
    }
}

fn assert_search_finds_win(root: &BattleState, choice_count: usize) {
    let solution = SearchEngine.solve_state(root, &forced_potion_policy(), &Sts2Content)
        .expect("the required potion has a legal route to an immediate win");
    assert!(solution.actions.iter().any(|action| matches!(
        action,
        PlannedAction::UsePotion { potion_slot: 0, choices: Some(choices), .. }
            if choices.len() == choice_count
    )), "expected {choice_count} choices in the legal potion route: {:?}", solution.actions);
    assert!(replay_actions_to_end(root, &solution.actions).won);
}

#[test]
fn search_keeps_a_winning_potion_route_with_five_choice_windows() {
    let root = regent_potion_root(true);
    let (_, sources) = verify_packed_resume(&root);
    assert_eq!(sources.len(), 5);
    assert_search_finds_win(&root, sources.len());
}

#[test]
fn search_replays_the_four_windows_when_only_stratagem_is_absent() {
    let root = regent_potion_root(false);
    assert_search_finds_win(&root, 4);
}

