use super::*;
use sts2_kernel::continuation::ContinuationFrame;
use sts2_search::por::enumerate_canonical_choices;
use sts2_types::RunRngType;

fn beat_down_root() -> BattleState {
    let deck = [
        CardId::BeatDown,
        CardId::ShrugItOff,
        CardId::Dazed,
        CardId::Headbutt,
        CardId::StrikeIronclad,
        CardId::StrikeIronclad,
        CardId::StrikeIronclad,
        CardId::StrikeIronclad,
    ];
    let mut root = build_combat(
        CharacterId::Ironclad, &deck, &[], &[], &[(MonsterId::Nibbit, 27)],
        RoomType::Monster, "BEAT_DOWN_STRIKE_INSTANCES",
    );
    let handles: Vec<_> = root.cards.iter().filter(|card| card.pile != PileType::Deck)
        .map(|card| card.handle).collect();
    assert_eq!(handles.len(), deck.len());
    root.player.hand.clear();
    root.player.draw.clear();
    root.player.discard.clear();
    for (index, handle) in handles.into_iter().enumerate() {
        let pile = match index {
            0 | 1 => { root.player.hand.push(handle); PileType::Hand }
            2 => { root.player.draw.push(handle); PileType::Draw }
            _ => { root.player.discard.push(handle); PileType::Discard }
        };
        root.card_mut(handle).unwrap().pile = pile;
    }
    root.player.energy = 5;
    *root.run_rngs.get_mut(RunRngType::CombatCardSelection) = Rng::from_seed(23);
    root.invalidate_hook_cache();
    root
}

fn play_beat_down(root: &BattleState) -> BattleState {
    let mut state = root.clone();
    let card = state.player.hand[0];
    CombatEngine::play_card(&mut state, &Sts2Content, card, None, &mut SmallVec::new()).unwrap();
    state
}

fn finish_turn_one(mut state: BattleState, indices: &[usize]) -> BattleState {
    assert_eq!(
        CombatEngine::resume_choice(&mut state, &Sts2Content, indices).unwrap(),
        StepOutcome::Completed,
    );
    let shrug = state.player.hand[0];
    assert_eq!(state.card(shrug).unwrap().id, CardId::ShrugItOff);
    CombatEngine::play_card(&mut state, &Sts2Content, shrug, None, &mut SmallVec::new()).unwrap();
    if let Some(strike) = state.player.hand.iter().copied()
        .find(|&handle| state.card(handle).unwrap().id == CardId::StrikeIronclad)
    {
        let target = state.enemy_handles[0];
        CombatEngine::play_card(&mut state, &Sts2Content, strike, Some(target), &mut SmallVec::new()).unwrap();
    }
    state
}

#[test]
fn beat_down_keeps_non_equivalent_headbutt_choices() {
    let root = beat_down_root();
    let mut paused = play_beat_down(&root);
    let pending = paused.pending.as_ref().expect("Headbutt must pause the Beat Down batch");
    let request = pending.request.clone();
    assert_eq!(request.source_id, "CARD.HEADBUTT");
    assert!(pending.frames.iter().any(|frame| matches!(
        frame,
        ContinuationFrame::CardPlayResume { card, resume_cards, .. }
            if *card == root.player.hand[0] && resume_cards.contains(&request.candidates[0])
    )));
    let all = enumerate_canonical_choices(&mut paused, &Sts2Content, &request, 16, false);
    let retained = enumerate_canonical_choices(&mut paused, &Sts2Content, &request, 16, true);
    let winning: Vec<_> = all.iter().filter(|indices| finish_turn_one(paused.clone(), indices).won).collect();
    assert!(!winning.is_empty());
    let policy = SearchPolicy {
        beam_width: 32, max_nodes: 2_000, max_turns: 1, time_budget_ms: 10_000,
        max_degree_of_parallelism: 1, allow_random_cards: true, use_beam_width_portfolio: false,
        ..Default::default()
    };
    let mut without_dedup = policy.clone();
    without_dedup.accelerations.enable_multiset_choice_dedup = false;
    let exhaustive = SearchEngine.solve_state(&root, &without_dedup, &Sts2Content).unwrap();
    let standard = SearchEngine.solve_state(&root, &policy, &Sts2Content).unwrap();
    let won_without_dedup = replay_actions_to_end(&root, &exhaustive.actions).won;
    let won_standard = replay_actions_to_end(&root, &standard.actions).won;
    println!("selection_rng_seed=23 all={all:?} kept={retained:?} winning={winning:?} default_win={won_standard} without_multiset_dedup_win={won_without_dedup}");
    println!("default={:?} without_multiset_dedup={:?}", standard.actions, exhaustive.actions);
    assert!(won_without_dedup, "search must be able to find the legal turn-one lethal");
    assert!(won_standard, "default search must keep a turn-one lethal Headbutt choice in Beat Down");
}

