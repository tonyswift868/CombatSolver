use super::*;
use sts2_kernel::FieldValue;

fn brew_root(wide: bool) -> BattleState {
    let mut hand = vec![
        CardId::StrikeIronclad, CardId::DefendIronclad, CardId::ShrugItOff,
        CardId::Inflame, CardId::Barricade,
    ];
    if wide {
        hand.extend([CardId::TrueGrit, CardId::BodySlam]);
    }
    hand.push(CardId::Headbutt);
    let hand_count = hand.len();
    let mut deck = hand;
    deck.extend([CardId::Dazed; 8]);
    deck.extend([CardId::StrikeIronclad; 7]);
    let mut root = build_combat(
        CharacterId::Ironclad, &deck, &[RelicId::Nunchaku], &[PotionId::GamblersBrew],
        &[(MonsterId::Nibbit, 60)], RoomType::Monster, "SIX_HEADBUTTS_AFTER_BREW",
    );
    let cards: Vec<_> = root.cards.iter().filter(|c| c.pile != PileType::Deck)
        .map(|c| c.handle).collect();
    assert_eq!(cards.len(), deck.len());
    root.player.hand.clear();
    root.player.draw.clear();
    root.player.discard.clear();
    root.player.exhaust.clear();
    root.player.play.clear();
    for (index, handle) in cards.into_iter().enumerate() {
        let pile = if index < hand_count {
            root.player.hand.push(handle);
            PileType::Hand
        } else if index < hand_count + 8 {
            root.player.draw.push(handle);
            PileType::Draw
        } else {
            root.player.discard.push(handle);
            PileType::Discard
        };
        root.card_mut(handle).unwrap().pile = pile;
    }
    let headbutt = root.card_mut(*root.player.hand.last().unwrap()).unwrap();
    // Hand Trick grants Sly. Two Mad Sciences (one upgraded) grant Replay 5.
    headbutt.keywords_added_from_outside.insert(CardKeywords::SLY);
    headbutt.base_replay_count = 5;
    root.player.relics[0].private_fields.insert(
        "Nunchaku._attacksPlayed", FieldValue::Int(4),
    );
    root.player.energy = 0;
    root.invalidate_hook_cache();
    root
}

fn assert_manual_brew_wins(root: &BattleState) {
    let mut state = root.clone();
    let headbutt = *state.player.hand.last().unwrap();
    let player = state.player.creature_handle;
    let result = CombatEngine::use_potion(
        &mut state, &Sts2Content, 0, Some(player), &mut SmallVec::new(),
    ).unwrap();
    let StepOutcome::NeedsChoice(request) = result else {
        panic!("Gambler's Brew must ask what to discard: {result:?}");
    };
    println!("brew_candidates={}", request.candidates.len());
    let selected = request.candidates.iter().position(|&card| card == headbutt).unwrap();
    let mut result = CombatEngine::resume_choice(&mut state, &Sts2Content, &[selected]).unwrap();
    for window in 2..=7 {
        let StepOutcome::NeedsChoice(ref request) = result else {
            panic!("Headbutt must ask at window {window}, got {result:?}");
        };
        assert_eq!(request.source_id, "CARD.HEADBUTT");
        result = CombatEngine::resume_choice(&mut state, &Sts2Content, &[0]).unwrap();
    }
    assert_eq!(result, StepOutcome::Completed);
    assert!(state.pending.is_none());
    assert_eq!(state.player.energy, 1);
    let enemy = state.enemy_handles[0];
    assert_eq!(state.creature(enemy).unwrap().current_hp, 6);
    let strike = state.player.hand[0];
    assert_eq!(state.card(strike).unwrap().id, CardId::StrikeIronclad);
    assert_eq!(
        CombatEngine::play_card(
            &mut state, &Sts2Content, strike, Some(enemy), &mut SmallVec::new(),
        ).unwrap(),
        StepOutcome::CombatEnded { won: true },
    );
    println!("direct=Victory windows=7");
}

fn assert_search_brew_wins(wide: bool) {
    let root = brew_root(wide);
    assert_manual_brew_wins(&root);
    let policy = SearchPolicy {
        potion_directives: vec![PotionSlotDirective {
            slot: 0,
            potion_id: PotionId::GamblersBrew,
            directive: SolverPotionDirective::Force,
        }],
        potion_hp_threshold_overrides: [(PotionId::GamblersBrew, 0)].into_iter().collect(),
        ..forced_potion_policy()
    };
    let result = SearchEngine.solve_state(&root, &policy, &Sts2Content).unwrap();
    let replay = replay_actions_to_end(&root, &result.actions);
    println!("search={:?} actions={:?} won={}", result.stats.termination, result.actions, replay.won);
    assert!(result.actions.iter().any(|action| matches!(
        action, PlannedAction::UsePotion { potion_slot: 0, choices: Some(choices), .. }
            if choices.len() == 7
    )), "search must retain the legal seven-window potion route");
    assert!(replay.won, "the returned plan must retain the legal turn-one win");
    assert!(!result.actions.iter().any(|action| matches!(action, PlannedAction::EndTurn { .. })));
}

#[test]
fn search_replays_seven_windows_with_six_brew_candidates() {
    assert_search_brew_wins(false);
}

#[test]
fn search_keeps_the_seven_window_win_with_eight_brew_candidates() {
    assert_search_brew_wins(true);
}

