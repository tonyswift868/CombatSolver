use crate::commands::card;
use crate::content_dispatch::ContentDispatcher;
use crate::continuation::{ContinuationFrame, DrawCompletion, DrawStage};
use crate::error::KernelError;
use crate::hooks;
use crate::ordering;
use crate::state::{
    BattleState, CardHandle, CardInst, CardTempFlags, CreatureHandle, OptCardHandle, OptI16,
};
use smallvec::SmallVec;
use sts2_types::{CardId, CardKeywords, CardPilePosition, CardStaticFlags, HookMask, HookSlot, PileType};

pub const MAX_CARDS_IN_HAND: usize = 10;

fn get_insertion_index(state: &mut BattleState, pile: PileType, pos: CardPilePosition) -> usize {
    let len = match pile {
        PileType::Draw => state.player.draw.len(),
        PileType::Hand => state.player.hand.len(),
        PileType::Discard => state.player.discard.len(),
        PileType::Exhaust => state.player.exhaust.len(),
        PileType::Play => state.player.play.len(),
        PileType::Deck => state.player.deck.len(),
        PileType::None => 0,
    };
    match pos {
        CardPilePosition::Top => 0,
        CardPilePosition::Random => state
            .run_rngs
            .get_mut(sts2_types::RunRngType::Shuffle)
            .next_int((len + 1) as i32)
            .unwrap_or(0) as usize,
        CardPilePosition::Bottom => len,
    }
}

fn move_card_in_combat_piles_sync(
    state: &mut BattleState,
    card: CardHandle,
    card_idx: usize,
    old_pile: PileType,
    dest_pile: PileType,
    pos: CardPilePosition,
    tables: &crate::content_dispatch::HookMaskTableView,
) {
    let rem_pos = state.remove_card_from_pile_vec_only(card, old_pile);
    let idx = get_insertion_index(state, dest_pile, pos);
    let (insert_idx, old_len) = state.insert_card_into_pile_vec_only(card, dest_pile, Some(idx));
    if card_idx < state.static_ctx.root_deck_prefix_len {
        state.deck_dirty.0 = true;
    }
    let may_have_hook = {
        let c = &mut state.cards[card_idx];
        c.pile = dest_pile;
        !c.removed_from_state
            && (tables.card_has_hook(c.id)
                || c.ext_index.is_some()
                || (!tables.afflictions_self_card_entered_only && c.affliction.is_some()))
    };
    if !may_have_hook {
        #[cfg(debug_assertions)]
        if state.hook_cache.dirty_mask == 0 && state.hook_cache.combat_has_player {
            let mut entries = [(crate::content_dispatch::CachedHookListener::Card(card), HookMask::EMPTY); 3];
            debug_assert_eq!(
                state.collect_card_hook_entries_at(tables, card_idx, card, &mut entries).0,
                0
            );
        }
        return;
    }
    if !state.try_update_hook_cache_for_combat_pile_move(
        card,
        card_idx,
        old_pile,
        rem_pos,
        dest_pile,
        insert_idx,
        old_len,
        tables,
    ) {
        state.invalidate_pile_hooks(
            crate::state::pile_dirty_bit(old_pile) | crate::state::pile_dirty_bit(dest_pile),
        );
    }
}

pub fn add_sync(
    state: &mut BattleState,
    card: CardHandle,
    mut pile: PileType,
    pos: CardPilePosition,
) {
    let tables = state.hook_cache.cached_tables;
    if let (Some(t), Some(card_idx)) = (tables, state.card_index(card)) {
        if state.hook_cache.dirty_mask == 0 {
            let old = state.cards[card_idx].pile;
            if crate::state::pile_dirty_bit(old) != 0
                && old != PileType::Deck
                && crate::state::pile_dirty_bit(pile) != 0
                && pile != PileType::Deck
            {
                let rem_pos = state.remove_card_from_pile_vec_only(card, old);
                if pile == PileType::Hand && state.player.hand.len() >= MAX_CARDS_IN_HAND {
                    pile = PileType::Discard;
                }
                let idx = get_insertion_index(state, pile, pos);
                let (insert_idx, old_len) =
                    state.insert_card_into_pile_vec_only(card, pile, Some(idx));
                if card_idx < state.static_ctx.root_deck_prefix_len {
                    state.deck_dirty.0 = true;
                }
                let may_have_hook = {
                    let c = &mut state.cards[card_idx];
                    c.pile = pile;
                    !c.removed_from_state
                        && (t.card_has_hook(c.id)
                            || c.ext_index.is_some()
                            || (!t.afflictions_self_card_entered_only && c.affliction.is_some()))
                };
                if !may_have_hook {
                    #[cfg(debug_assertions)]
                    if state.hook_cache.combat_has_player {
                        let mut entries = [(crate::content_dispatch::CachedHookListener::Card(card), HookMask::EMPTY); 3];
                        debug_assert_eq!(
                            state.collect_card_hook_entries_at(t, card_idx, card, &mut entries).0,
                            0
                        );
                    }
                    return;
                }
                if !state.try_update_hook_cache_for_combat_pile_move(
                    card,
                    card_idx,
                    old,
                    rem_pos,
                    pile,
                    insert_idx,
                    old_len,
                    t,
                ) {
                    state.invalidate_pile_hooks(
                        crate::state::pile_dirty_bit(old) | crate::state::pile_dirty_bit(pile),
                    );
                }
                return;
            }
        }
    }
    state.remove_card_from_current_pile_with_tables(card, tables);
    if pile == PileType::Hand && state.player.hand.len() >= MAX_CARDS_IN_HAND {
        pile = PileType::Discard;
    }
    let idx = get_insertion_index(state, pile, pos);
    state.add_card_to_pile_at_with_tables(card, pile, Some(idx), tables);
}

pub fn add_and_notify(
    state: &mut BattleState,
    content: &dyn ContentDispatcher,
    cards: &[CardHandle],
    pile: PileType,
    pos: CardPilePosition,
) -> Result<(), KernelError> {
    if cards.is_empty() || hooks::is_ending_checked(state, content)? || !state.is_live_combat() {
        return Ok(());
    }
    let tables = state
        .hook_cache
        .cached_tables
        .or_else(|| content.hook_mask_tables());
    let dest_is_combat = crate::state::pile_dirty_bit(pile) != 0 && pile != PileType::Deck;
    if cards.len() == 1 {
        let c = cards[0];
        let old = state.card(c).map_or(PileType::None, |ci| ci.pile);
        if matches!(old, PileType::None | PileType::Deck)
            || state.player_creature().is_none_or(|cr| cr.is_dead())
        {
            return Ok(());
        }
        let mut dest = pile;
        if dest == PileType::Hand && state.player.hand.len() >= MAX_CARDS_IN_HAND {
            dest = PileType::Discard;
        }
        if dest_is_combat && state.hook_cache.dirty_mask == 0 {
            if let (Some(t), Some(card_idx)) = (tables, state.card_index(c)) {
                move_card_in_combat_piles_sync(state, c, card_idx, old, dest, pos, t);
                if old != dest && state.card(c).is_some() {
                    hooks::after_card_changed_piles(state, content, c, old)?;
                }
                return Ok(());
            }
        }
        state.remove_card_from_current_pile_with_tables(c, tables);
        let idx = get_insertion_index(state, dest, pos);
        state.add_card_to_pile_at_with_tables(c, dest, Some(idx), tables);
        if old != dest && state.card(c).is_some() {
            hooks::after_card_changed_piles(state, content, c, old)?;
        }
        return Ok(());
    }
    let mut moved: SmallVec<[(CardHandle, PileType); 16]> = SmallVec::new();
    for &c in cards {
        let old = state.card(c).map_or(PileType::None, |ci| ci.pile);
        if matches!(old, PileType::None | PileType::Deck) || state.player_creature().is_none_or(|cr| cr.is_dead()) {
            continue;
        }
        let mut dest = pile;
        if dest == PileType::Hand && state.player.hand.len() >= MAX_CARDS_IN_HAND {
            dest = PileType::Discard;
        }
        if dest_is_combat && state.hook_cache.dirty_mask == 0 {
            if let (Some(t), Some(card_idx)) = (tables, state.card_index(c)) {
                move_card_in_combat_piles_sync(state, c, card_idx, old, dest, pos, t);
                if old != dest && state.card(c).is_some() {
                    moved.push((c, old));
                }
                continue;
            }
        }
        state.remove_card_from_current_pile_with_tables(c, tables);
        let idx = get_insertion_index(state, dest, pos);
        state.add_card_to_pile_at_with_tables(c, dest, Some(idx), tables);
        let new_pile = state.card(c).map_or(PileType::None, |ci| ci.pile);
        if old != new_pile {
            moved.push((c, old));
        }
    }
    for (c, old) in moved {
        hooks::after_card_changed_piles(state, content, c, old)?;
    }
    Ok(())
}

pub fn remove(state: &mut BattleState, card: CardHandle) {
    remove_with_tables(state, card, None);
}

pub(crate) fn remove_with_tables(
    state: &mut BattleState,
    card: CardHandle,
    tables: Option<&crate::content_dispatch::HookMaskTableView>,
) {
    let tables = tables.or(state.hook_cache.cached_tables);
    let has_hook = tables.is_none_or(|t| state.card_has_any_hook(t, card));
    let old = state.remove_card_from_current_pile_with_tables(card, tables);
    if let Some(c) = state.card_mut(card) {
        c.removed_from_state = true;
    }
    state.semantic_history.cost_overflow_order.retain(|&entry| entry != card);
    if old == PileType::None && has_hook {
        state.invalidate_pile_hooks(crate::state::HOOK_DIRTY_PILES);
    }
}

pub fn exhaust(
    state: &mut BattleState,
    content: &dyn ContentDispatcher,
    card: CardHandle,
    caused_by_ethereal: bool,
) -> Result<(), KernelError> {
    if hooks::is_over_or_ending_checked(state, content)? {
        return Ok(());
    }
    let departed_hand = state.card(card).is_some_and(|c| c.pile == PileType::Hand);
    add_and_notify(state, content, &[card], PileType::Exhaust, CardPilePosition::Bottom)?;
    state.record_exhaust();
    hooks::after_card_exhausted(state, content, card, caused_by_ethereal)?;
    if departed_hand && !caused_by_ethereal {
        if let Some(pending) = &mut state.pending {
            pending.frames.insert(0, ContinuationFrame::ExhaustResume {
                remaining_cards: Vec::new(),
                notify_hand_departure: true,
            });
        } else {
            check_for_empty_hand(state, content)?;
        }
    }
    Ok(())
}

pub fn exhaust_batch(
    state: &mut BattleState,
    content: &dyn ContentDispatcher,
    cards: &[CardHandle],
) -> Result<(), KernelError> {
    resume_exhaust_batch(state, content, cards, false)
}

pub(crate) fn resume_exhaust_batch(
    state: &mut BattleState,
    content: &dyn ContentDispatcher,
    cards: &[CardHandle],
    notify_departure: bool,
) -> Result<(), KernelError> {
    notify_hand_departure(state, content, notify_departure)?;
    let mut remaining = cards.iter();
    while state.pending.is_none() {
        let Some(&card) = remaining.next() else { break };
        exhaust(state, content, card, false)?;
    }
    if !remaining.as_slice().is_empty() {
        if let Some(pending) = &mut state.pending {
            pending.frames.insert(0, ContinuationFrame::ExhaustResume {
                remaining_cards: remaining.as_slice().to_vec(),
                notify_hand_departure: false,
            });
        }
    }
    Ok(())
}

pub fn move_to_result_pile_without_playing(
    state: &mut BattleState,
    content: &dyn ContentDispatcher,
    card: CardHandle,
) -> Result<(), KernelError> {
    crate::engine::CombatEngine::move_to_result_pile_without_playing(state, content, card)
}

pub fn notify_hand_departure(
    state: &mut BattleState,
    content: &dyn ContentDispatcher,
    departed_hand: bool,
) -> Result<(), KernelError> {
    if departed_hand {
        check_for_empty_hand(state, content)?;
    }
    Ok(())
}

pub fn check_for_empty_hand(
    state: &mut BattleState,
    content: &dyn ContentDispatcher,
) -> Result<(), KernelError> {
    if state.is_live_combat()
        && state.player.card_or_potion_effect_depth == 0
        && state.player.hand.is_empty()
        && state.player_creature().is_some_and(|c| c.is_alive())
    {
        hooks::after_hand_emptied(state, content)?;
    }
    Ok(())
}

pub fn shuffle_if_necessary(
    state: &mut BattleState,
    content: &dyn ContentDispatcher,
) -> Result<(), KernelError> {
    if state.player.draw.is_empty() && !state.player.discard.is_empty() {
        shuffle(state, content)?;
    }
    Ok(())
}

pub fn create_card_in_combat(
    state: &mut BattleState,
    content: &dyn ContentDispatcher,
    card_id: CardId,
    upgrade_level: i32,
) -> Result<CardHandle, KernelError> {
    let meta = state.fast_card_meta(content, card_id)?;
    let handle = CardHandle(state.next_card_handle);
    state.next_card_handle += 1;
    let mut temp_flags = CardTempFlags::empty();
    if meta.flags.contains(CardStaticFlags::IS_X_ENERGY_COST) {
        temp_flags |= CardTempFlags::COSTS_X_ENERGY;
    }
    state.push_card(CardInst {
        handle,
        id: card_id,
        upgrade_level: 0,
        canonical_base_energy_cost: meta
            .canonical_energy_cost
            .clamp(i16::MIN as i32, i16::MAX as i32) as i16,
        base_energy_cost: meta
            .canonical_energy_cost
            .clamp(i16::MIN as i32, i16::MAX as i32) as i16,
        captured_energy_x_value: 0,
        base_replay_count: 0,
        floor_added_to_deck: OptI16::NONE,
        deck_card_handle: OptCardHandle::NONE,
        clone_of_handle: OptCardHandle::NONE,
        temp_cost_override_this_turn: OptI16::NONE,
        temp_cost_override_this_turn_or_until_played: OptI16::NONE,
        temp_cost_override_this_combat: OptI16::NONE,
        local_keywords: meta.base_keywords,
        keywords_added_from_outside: CardKeywords::empty(),
        keywords_removed_from_outside: CardKeywords::empty(),
        temp_flags,
        affliction: None,
        ext_index: None,
        pile: PileType::None,
        removed_from_state: false,
        transform_into_after_play: None,
    });
    for _ in 0..upgrade_level {
        card::upgrade(state, content, handle)?;
    }
    Ok(handle)
}

pub(crate) fn enter_combat_at_index_unchecked_not_ending_new(
    state: &mut BattleState,
    content: &dyn ContentDispatcher,
    card_handle: CardHandle,
    pile: PileType,
    index: usize,
    record_generated: bool,
) -> Result<(), KernelError> {
    enter_combat_internal(
        state,
        content,
        card_handle,
        pile,
        CardPilePosition::Bottom,
        Some(index),
        record_generated,
        true,
        true,
    )
}

pub fn enter_combat(
    state: &mut BattleState,
    content: &dyn ContentDispatcher,
    card_handle: CardHandle,
    pile: PileType,
    pos: CardPilePosition,
    record_generated: bool,
) -> Result<(), KernelError> {
    enter_combat_internal(
        state,
        content,
        card_handle,
        pile,
        pos,
        None,
        record_generated,
        false,
        false,
    )
}

pub fn enter_combat_at_index(
    state: &mut BattleState,
    content: &dyn ContentDispatcher,
    card_handle: CardHandle,
    pile: PileType,
    index: usize,
    record_generated: bool,
) -> Result<(), KernelError> {
    enter_combat_internal(
        state,
        content,
        card_handle,
        pile,
        CardPilePosition::Bottom,
        Some(index),
        record_generated,
        false,
        false,
    )
}

#[allow(clippy::too_many_arguments)]
fn enter_combat_internal(
    state: &mut BattleState,
    content: &dyn ContentDispatcher,
    card_handle: CardHandle,
    mut pile: PileType,
    pos: CardPilePosition,
    insertion_index: Option<usize>,
    record_generated: bool,
    skip_ending_check: bool,
    is_new_unplaced: bool,
) -> Result<(), KernelError> {
    if !matches!(
        pile,
        PileType::Draw | PileType::Hand | PileType::Discard | PileType::Exhaust | PileType::Play
    ) {
        return Err(KernelError::InvalidAction(
            "new combat cards must enter a combat pile".to_owned(),
        ));
    }
    let is_sadness = state
        .card(card_handle)
        .is_some_and(|c| c.id == CardId::Sadness);
    if (!skip_ending_check && hooks::is_ending_checked(state, content)?)
        || (insertion_index.is_none() && state.player_creature().is_none_or(|c| c.is_dead()))
    {
        #[cfg(debug_assertions)]
        if skip_ending_check {
            debug_assert!(!hooks::is_ending_checked(state, content)?);
        }
        if record_generated {
            state.player.counters.cards_generated_this_combat += 1;
            if is_sadness {
                state.player.counters.sadness_generated_this_combat += 1;
            }
        }
        return Ok(());
    }
    let tables = state
        .hook_cache
        .cached_tables
        .or_else(|| content.hook_mask_tables());
    if let Some(idx) = insertion_index {
        if !is_new_unplaced
            && state
                .card(card_handle)
                .is_some_and(|c| c.pile != PileType::None)
        {
            state.remove_card_from_current_pile_with_tables(card_handle, tables);
        } else {
            #[cfg(debug_assertions)]
            debug_assert!(
                state
                    .card(card_handle)
                    .is_some_and(|c| c.pile == PileType::None)
            );
        }
        if pile == PileType::Hand && state.player.hand.len() >= MAX_CARDS_IN_HAND {
            pile = PileType::Discard;
        }
        state.add_card_to_pile_at_with_tables(card_handle, pile, Some(idx), tables);
    } else {
        add_sync(state, card_handle, pile, pos);
    }
    if record_generated {
        state.player.counters.cards_generated_this_combat += 1;
        if is_sadness {
            state.player.counters.sadness_generated_this_combat += 1;
        }
    }
    hooks::after_card_entered_combat(state, content, card_handle)
}

pub fn add_generated_card_to_combat(
    state: &mut BattleState,
    content: &dyn ContentDispatcher,
    card_id: CardId,
    pile: PileType,
    pos: CardPilePosition,
    upgrade_level: i32,
    creator: Option<CreatureHandle>,
) -> Result<CardHandle, KernelError> {
    let card_handle = create_card_in_combat(state, content, card_id, upgrade_level)?;
    enter_combat(state, content, card_handle, pile, pos, creator.is_some())?;
    hooks::after_card_generated(state, content, card_handle, creator)?;
    hooks::after_card_generated_for_combat(state, content, card_handle, creator)?;
    Ok(card_handle)
}

pub fn shuffle(
    state: &mut BattleState,
    content: &dyn ContentDispatcher,
) -> Result<(), KernelError> {
    if hooks::is_over_or_ending_checked(state, content)? {
        return Ok(());
    }
    let mut combined: SmallVec<[CardHandle; 256]> = state
        .player
        .discard
        .iter()
        .copied()
        .chain(state.player.draw.iter().copied())
        .collect();
    let mut shuffle_rng = *state.run_rngs.get(sts2_types::RunRngType::Shuffle);
    ordering::stable_shuffle_cards(state, content, &mut combined, &mut shuffle_rng)?;
    *state.run_rngs.get_mut(sts2_types::RunRngType::Shuffle) = shuffle_rng;

    if !state.card_extensions.is_empty() {
        let enchanted_cards: SmallVec<[CardHandle; 8]> = combined
            .iter()
            .copied()
            .filter(|&h| {
                state
                    .card(h)
                    .and_then(|c| state.card_ext(c.ext_index))
                    .and_then(|e| e.enchantment.as_ref())
                    .is_some()
            })
            .collect();
        for ch in enchanted_cards {
            content.enchantment_modify_shuffle_order(state, ch, &mut combined, false)?;
        }
    }

    let had_hooked_cards = (state.hook_cache.dirty_mask
        & (crate::state::HOOK_DIRTY_DRAW | crate::state::HOOK_DIRTY_DISCARD))
        != 0
        || !state.hook_cache.listener_discard.is_empty()
        || !state.hook_cache.listener_draw.is_empty();
    state.player.discard.clear();
    state.player.draw.clear();
    for &c in &combined {
        state.player.draw.push(c);
        if let Some(idx) = state.card_index(c) {
            if idx < state.static_ctx.root_deck_prefix_len || state.cards[idx].pile == PileType::Deck {
                state.deck_dirty.0 = true;
            }
            state.cards[idx].pile = PileType::Draw;
        }
    }
    if had_hooked_cards {
        state.invalidate_pile_hooks(
            crate::state::HOOK_DIRTY_DRAW | crate::state::HOOK_DIRTY_DISCARD,
        );
    }
    state.semantic_history.shuffle_event_count += 1;
    hooks::after_shuffle(state, content)?;
    Ok(())
}

pub fn draw_and_discard_nonzero_cost(
    state: &mut BattleState,
    content: &dyn ContentDispatcher,
    count: i32,
) -> Result<(), KernelError> {
    resume_draw(state, content, count, false, DrawStage::Start, DrawCompletion::DiscardNonzeroCost(Vec::new()))?;
    Ok(())
}

fn discard_nonzero_cost_draws(
    state: &mut BattleState,
    content: &dyn ContentDispatcher,
    drawn: &[CardHandle],
) -> Result<(), KernelError> {
    let mut to_discard: SmallVec<[CardHandle; 8]> = SmallVec::new();
    for &handle in drawn {
        let Some(card) = state.card(handle) else {
            continue;
        };
        let is_x = content
            .card_meta(card.id)?
            .flags
            .contains(CardStaticFlags::IS_X_ENERGY_COST);
        if is_x || ordering::resolve_energy_cost(state, content, handle)? != 0 {
            to_discard.push(handle);
        }
    }
    card::discard_batch(state, content, &to_discard)?;
    Ok(())
}

pub fn draw(
    state: &mut BattleState,
    content: &dyn ContentDispatcher,
    count: i32,
    from_hand_draw: bool,
) -> Result<SmallVec<[CardHandle; 10]>, KernelError> {
    resume_draw(state, content, count, from_hand_draw, DrawStage::Start, DrawCompletion::Ignore)
}

/// A suspended draw delivers its actual cards to the enclosing card's resume step.
pub fn draw_for_card(
    state: &mut BattleState,
    content: &dyn ContentDispatcher,
    count: i32,
) -> Result<Option<SmallVec<[CardHandle; 10]>>, KernelError> {
    let drawn = resume_draw(state, content, count, false, DrawStage::Start, DrawCompletion::ReturnToCard(Vec::new()))?;
    Ok(state.pending.is_none().then_some(drawn))
}

pub(crate) fn resume_draw(
    state: &mut BattleState,
    content: &dyn ContentDispatcher,
    count: i32,
    from_hand_draw: bool,
    stage: DrawStage,
    mut completion: DrawCompletion,
) -> Result<SmallVec<[CardHandle; 10]>, KernelError> {
    let (mut drawn, remaining_draws, stage) = if state.pending.is_some() {
        (SmallVec::new(), count, stage)
    } else if count <= 0
        || hooks::is_over_or_ending_checked(state, content)?
        || (stage == DrawStage::Start && !hooks::should_draw(state, content, from_hand_draw)?)
        || (stage == DrawStage::AfterShuffle && state.player.draw.is_empty())
    {
        (SmallVec::new(), 0, stage)
    } else {
        draw_directly(state, content, count, from_hand_draw)?
    };

    if let Some(pending) = state.pending.as_mut() {
        if let DrawCompletion::DiscardNonzeroCost(cards) | DrawCompletion::ReturnToCard(cards) = &mut completion {
            cards.extend_from_slice(&drawn);
        }
        // A hook can start a second draw. Each invocation resumes only its own draw loop.
        pending.frames.insert(0, ContinuationFrame::DrawResume {
            remaining_draws,
            from_hand_draw,
            stage,
            completion,
        });
        return Ok(drawn);
    }

    let (mut prior, discard) = match completion {
        DrawCompletion::Ignore => return Ok(drawn),
        DrawCompletion::DiscardNonzeroCost(cards) => (cards, true),
        DrawCompletion::ReturnToCard(cards) => (cards, false),
    };
    if !prior.is_empty() {
        prior.extend_from_slice(&drawn);
        drawn = SmallVec::from_vec(prior);
    }
    if discard {
        discard_nonzero_cost_draws(state, content, &drawn)?;
    }
    Ok(drawn)
}

fn draw_directly(
    state: &mut BattleState,
    content: &dyn ContentDispatcher,
    count: i32,
    from_hand_draw: bool,
) -> Result<(SmallVec<[CardHandle; 10]>, i32, DrawStage), KernelError> {
    const DRAW_HOOK_MASK: HookMask = HookMask::EMPTY
        .with(HookSlot::AfterCardDrawnEarly)
        .with(HookSlot::AfterCardDrawn);
    let tables = state
        .hook_cache
        .cached_tables
        .or_else(|| content.hook_mask_tables());
    let mut drawn = SmallVec::new();
    let mut remaining = count as usize;

    if remaining >= 1
        && state.hook_cache.masks_are_valid()
        && !state.hook_cache.masks.combat_combined.intersects(DRAW_HOOK_MASK)
    {
        let mut need_slow_loop = false;
        while remaining > 0 && state.player.hand.len() < MAX_CARDS_IN_HAND {
            if state.player.draw.is_empty() {
                if state.player.discard.is_empty() {
                    break;
                }
                shuffle(state, content)?;
                if state.pending.is_some() {
                    return Ok((drawn, remaining as i32, DrawStage::AfterShuffle));
                }
                if hooks::is_over_or_ending_checked(state, content)? {
                    break;
                }
                if !state.hook_cache.masks_are_valid()
                    || state.hook_cache.masks.combat_combined.intersects(DRAW_HOOK_MASK)
                {
                    need_slow_loop = true;
                    break;
                }
                if state.player.draw.is_empty() || state.player.hand.len() >= MAX_CARDS_IN_HAND {
                    break;
                }
            }

            let hand_space = MAX_CARDS_IN_HAND - state.player.hand.len();
            let batch_n = remaining.min(hand_space).min(state.player.draw.len());
            let drawn_start = drawn.len();
            if batch_n == 1 {
                let card = state.player.draw.remove(0);
                drawn.push(card);
                state.player.hand.push(card);
            } else {
                {
                    let src = &state.player.draw[..batch_n];
                    drawn.extend_from_slice(src);
                    state.player.hand.extend_from_slice(src);
                }
                let draw_len = state.player.draw.len();
                state.player.draw.copy_within(batch_n.., 0);
                state.player.draw.truncate(draw_len - batch_n);
            }

            let live = state.is_live_combat();
            let tk = if live {
                state.semantic_history.card_drawn.reserve(batch_n);
                Some(state.current_turn_key())
            } else {
                None
            };
            let drawn_end = drawn_start + batch_n;
            let mut d_i = drawn_start;
            while d_i < drawn_end {
                let card = drawn[d_i];
                d_i += 1;
                let card_idx_opt = state.card_index(card);
                if let Some(ci_idx) = card_idx_opt {
                    let (card_id, has_ext, has_aff) = {
                        let ci = &mut state.cards[ci_idx];
                        if ci_idx < state.static_ctx.root_deck_prefix_len || ci.pile == PileType::Deck
                        {
                            state.deck_dirty.0 = true;
                        }
                        ci.pile = PileType::Hand;
                        (ci.id, ci.ext_index.is_some(), ci.affliction.is_some())
                    };
                    let may_have_hook = tables.is_none_or(|t| {
                        t.card_has_hook(card_id)
                            || has_ext
                            || (!t.afflictions_self_card_entered_only && has_aff)
                    });
                    if may_have_hook {
                        state.update_drawn_card_hook_cache(card, card_idx_opt, tables);
                    } else {
                        #[cfg(debug_assertions)]
                        if let Some(t) = tables {
                            let mut entries =
                                [(crate::content_dispatch::CachedHookListener::Card(card), HookMask::EMPTY); 3];
                            debug_assert_eq!(
                                state.collect_card_hook_entries_at(t, ci_idx, card, &mut entries).0,
                                0
                            );
                        }
                    }
                    if let Some(tk_val) = tk {
                        let card_type = state.fast_card_resolved_type(content, card, card_id)?;
                        state
                            .semantic_history
                            .record_card_drawn_tk(tk_val, card_type, from_hand_draw);
                    }
                } else {
                    if let Some(ci) = state.card_mut(card) {
                        ci.pile = PileType::Hand;
                    }
                    state.update_drawn_card_hook_cache(card, None, tables);
                    if let Some(tk_val) = tk {
                        let card_type = content.card_resolved_type(state, card)?;
                        state
                            .semantic_history
                            .record_card_drawn_tk(tk_val, card_type, from_hand_draw);
                    }
                }
            }
            state.player.counters.cards_drawn_this_combat += batch_n as i32;
            remaining -= batch_n;
        }
        if !need_slow_loop || remaining == 0 {
            return Ok((drawn, 0, DrawStage::Drawing));
        }
    }

    let rem_i32 = remaining as i32;
    for i in 0..rem_i32 {
        if state.player.hand.len() >= MAX_CARDS_IN_HAND
            || (i > 0 && hooks::is_over_or_ending_checked(state, content)?)
        {
            break;
        }
        shuffle_if_necessary(state, content)?;
        if state.pending.is_some() {
            return Ok((drawn, rem_i32 - i, DrawStage::AfterShuffle));
        }
        let Some(&card) = state.player.draw.first() else {
            break;
        };
        if state.player.hand.len() >= MAX_CARDS_IN_HAND {
            break;
        }
        let card_idx_opt = state.card_index(card);
        state.player.draw.remove(0);
        state.player.hand.push(card);
        let card_id_opt = if let Some(ci_idx) = card_idx_opt {
            let (card_id, has_ext, has_aff) = {
                let ci = &mut state.cards[ci_idx];
                if ci_idx < state.static_ctx.root_deck_prefix_len || ci.pile == PileType::Deck {
                    state.deck_dirty.0 = true;
                }
                ci.pile = PileType::Hand;
                (ci.id, ci.ext_index.is_some(), ci.affliction.is_some())
            };
            let may_have_hook = tables.is_none_or(|t| {
                t.card_has_hook(card_id)
                    || has_ext
                    || (!t.afflictions_self_card_entered_only && has_aff)
            });
            if may_have_hook {
                state.update_drawn_card_hook_cache(card, card_idx_opt, tables);
            } else {
                #[cfg(debug_assertions)]
                if let Some(t) = tables {
                    let mut entries =
                        [(crate::content_dispatch::CachedHookListener::Card(card), HookMask::EMPTY); 3];
                    debug_assert_eq!(
                        state.collect_card_hook_entries_at(t, ci_idx, card, &mut entries).0,
                        0
                    );
                }
            }
            Some(card_id)
        } else {
            if let Some(ci) = state.card_mut(card) {
                ci.pile = PileType::Hand;
            }
            state.update_drawn_card_hook_cache(card, None, tables);
            None
        };
        state.player.counters.cards_drawn_this_combat += 1;
        if state.is_live_combat() {
            let card_type = match card_id_opt {
                Some(card_id) => state.fast_card_resolved_type(content, card, card_id)?,
                None => content.card_resolved_type(state, card)?,
            };
            state.record_card_drawn(card_type, from_hand_draw);
        }
        drawn.push(card);
        hooks::after_card_drawn(state, content, card, from_hand_draw)?;
        if state.pending.is_some() {
            return Ok((drawn, rem_i32 - i - 1, DrawStage::Drawing));
        }
    }
    Ok((drawn, 0, DrawStage::Drawing))
}

#[inline(never)]
fn card_has_known_combat_keyword(
    state: &BattleState,
    tables: &crate::content_dispatch::HookMaskTableView,
    cid: CardId,
    aff_id: Option<sts2_types::AfflictionId>,
    kw: CardKeywords,
) -> Option<bool> {
    if !kw.intersects(CardKeywords::ETHEREAL | CardKeywords::RETAIN) {
        Some(false)
    } else if kw == CardKeywords::ETHEREAL {
        if aff_id != Some(sts2_types::AfflictionId::Hexed) {
            Some(false)
        } else {
            Some(
                state.player.is_active_for_hooks
                    && state.player_creature().is_some_and(|c| {
                        !c.is_detached
                            && state.contains_creature(c.handle)
                            && c.powers
                                .iter()
                                .any(|p| p.id == sts2_types::PowerId::HexPower)
                    }),
            )
        }
    } else if kw == CardKeywords::RETAIN {
        if !tables
            .card_metas
            .get(cid as usize)
            .is_some_and(|m| m.base_tags.contains(sts2_types::CardTags::SHIV))
        {
            Some(false)
        } else {
            Some(
                state.player.is_active_for_hooks
                    && state.player_creature().is_some_and(|c| {
                        !c.is_detached
                            && state.contains_creature(c.handle)
                            && c.powers
                                .iter()
                                .any(|p| p.id == sts2_types::PowerId::PhantomBladesPower)
                    }),
            )
        }
    } else {
        None
    }
}

pub fn card_has_keyword(
    state: &mut BattleState,
    content: &dyn ContentDispatcher,
    card: CardHandle,
    kw: CardKeywords,
) -> Result<bool, KernelError> {
    let ci = state
        .card(card)
        .ok_or_else(|| KernelError::InvalidState("missing card".to_owned()))?;
    if (kw == CardKeywords::RETAIN
        && ci.temp_flags.contains(CardTempFlags::TEMPORARY_RETAIN_TURN))
        || (kw == CardKeywords::SLY
            && ci.temp_flags.contains(CardTempFlags::TEMPORARY_SLY_TURN))
    {
        return Ok(true);
    }
    let base = ci.effective_keywords_base();
    if base.contains(kw) {
        return Ok(true);
    }
    if !state.is_in_progress {
        return Ok(false);
    }
    #[cfg(not(debug_assertions))]
    if state.hook_cache.masks_are_valid()
        && !state
            .hook_cache
            .masks
            .combat_combined
            .contains(sts2_types::HookSlot::TryModifyKeywordsInCombat)
    {
        return Ok(false);
    }
    if let Some(tables) = state
        .hook_cache
        .cached_tables
        .or_else(|| content.hook_mask_tables())
    {
        if tables.keywords_in_combat_known_only {
            if let Some(ans) = card_has_known_combat_keyword(
                state,
                tables,
                ci.id,
                ci.affliction.map(|a| a.id),
                kw,
            ) {
                #[cfg(debug_assertions)]
                debug_assert_eq!(
                    ans,
                    hooks::modify_keywords_in_combat(state, content, card, base)?.contains(kw)
                );
                return Ok(ans);
            }
        }
    }
    let modified = hooks::modify_keywords_in_combat(state, content, card, base)?;
    Ok(modified.contains(kw))
}
