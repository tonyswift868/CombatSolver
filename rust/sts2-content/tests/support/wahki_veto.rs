use super::*;

use std::cell::Cell;
use sts2_kernel::commands::damage::{AttackBuilder, AttackTargetSpec};
use sts2_kernel::content_dispatch::{CardPlayContext, CardPlayOutcome, HookMaskTableView};
use sts2_kernel::{HookArgs, HookListener, HookResult, KernelError, PowerInst};
use sts2_types::{CardMeta, EnchantmentId, MonsterMeta, OrbId, OrbMeta, PotionId, PotionMeta, PowerMeta, RelicMeta};

// Observe real content callbacks while preserving the return value and arguments.
#[derive(Default)]
struct VetoCounter(Cell<usize>);

impl ContentDispatcher for VetoCounter {
    fn card_meta(&self, id: CardId) -> Result<&'static CardMeta, KernelError> {
        Sts2Content.card_meta(id)
    }

    fn power_meta(&self, id: PowerId) -> Result<&'static PowerMeta, KernelError> {
        Sts2Content.power_meta(id)
    }

    fn relic_meta(&self, id: RelicId) -> Result<&'static RelicMeta, KernelError> {
        Sts2Content.relic_meta(id)
    }

    fn potion_meta(&self, id: PotionId) -> Result<&'static PotionMeta, KernelError> {
        Sts2Content.potion_meta(id)
    }

    fn monster_meta(&self, id: MonsterId) -> Result<&'static MonsterMeta, KernelError> {
        Sts2Content.monster_meta(id)
    }

    fn orb_meta(&self, id: OrbId) -> Result<&'static OrbMeta, KernelError> {
        Sts2Content.orb_meta(id)
    }

    fn card_is_playable(&self, state: &BattleState, card: CardHandle) -> Result<bool, KernelError> {
        Sts2Content.card_is_playable(state, card)
    }

    fn card_on_play(
        &self,
        state: &mut BattleState,
        ctx: &CardPlayContext,
        choice_queue: &mut SmallVec<[Vec<usize>; 2]>,
        resume_step: u8,
    ) -> Result<CardPlayOutcome, KernelError> {
        Sts2Content.card_on_play(state, ctx, choice_queue, resume_step)
    }

    fn card_on_play_resume_after_select(
        &self,
        state: &mut BattleState,
        ctx: &CardPlayContext,
        selected: &[CardHandle],
        resume_step: u8,
    ) -> Result<CardPlayOutcome, KernelError> {
        Sts2Content.card_on_play_resume_after_select(state, ctx, selected, resume_step)
    }

    fn card_on_upgrade(&self, state: &mut BattleState, card: CardHandle) -> Result<(), KernelError> {
        Sts2Content.card_on_upgrade(state, card)
    }

    fn card_comparison_base_values(
        &self,
        state: &BattleState,
        card: CardHandle,
    ) -> Result<SmallVec<[(&'static str, Dec); 4]>, KernelError> {
        Sts2Content.card_comparison_base_values(state, card)
    }

    fn monster_initial_hp_range(
        &self,
        state: &BattleState,
        monster_id: MonsterId,
    ) -> Result<(i32, i32), KernelError> {
        Sts2Content.monster_initial_hp_range(state, monster_id)
    }

    fn monster_setup_for_combat(
        &self,
        state: &mut BattleState,
        creature: CreatureHandle,
    ) -> Result<(), KernelError> {
        Sts2Content.monster_setup_for_combat(state, creature)
    }

    fn monster_after_added_to_room(
        &self,
        state: &mut BattleState,
        creature: CreatureHandle,
    ) -> Result<(), KernelError> {
        Sts2Content.monster_after_added_to_room(state, creature)
    }

    fn monster_roll_move(
        &self,
        state: &mut BattleState,
        creature: CreatureHandle,
    ) -> Result<(), KernelError> {
        Sts2Content.monster_roll_move(state, creature)
    }

    fn monster_perform_move(
        &self,
        state: &mut BattleState,
        creature: CreatureHandle,
    ) -> Result<(), KernelError> {
        Sts2Content.monster_perform_move(state, creature)
    }

    fn orb_passive(
        &self,
        state: &mut BattleState,
        orb_idx: usize,
        target: Option<CreatureHandle>,
    ) -> Result<SmallVec<[CreatureHandle; 4]>, KernelError> {
        Sts2Content.orb_passive(state, orb_idx, target)
    }

    fn orb_evoke(
        &self,
        state: &mut BattleState,
        orb_idx: usize,
    ) -> Result<SmallVec<[CreatureHandle; 4]>, KernelError> {
        Sts2Content.orb_evoke(state, orb_idx)
    }

    fn orb_before_turn_end(&self, state: &mut BattleState, orb_idx: usize) -> Result<(), KernelError> {
        Sts2Content.orb_before_turn_end(state, orb_idx)
    }

    fn orb_after_turn_start(&self, state: &mut BattleState, orb_idx: usize) -> Result<(), KernelError> {
        Sts2Content.orb_after_turn_start(state, orb_idx)
    }

    fn potion_on_use(
        &self,
        state: &mut BattleState,
        potion_id: PotionId,
        target: Option<CreatureHandle>,
        choice_queue: &mut SmallVec<[Vec<usize>; 2]>,
        resume_step: u8,
    ) -> Result<CardPlayOutcome, KernelError> {
        Sts2Content.potion_on_use(state, potion_id, target, choice_queue, resume_step)
    }

    fn potion_on_use_resume_after_select(
        &self,
        state: &mut BattleState,
        potion_id: PotionId,
        target: Option<CreatureHandle>,
        selected: &[CardHandle],
        resume_step: u8,
    ) -> Result<CardPlayOutcome, KernelError> {
        Sts2Content.potion_on_use_resume_after_select(state, potion_id, target, selected, resume_step)
    }

    fn resume_hook_choice(
        &self,
        state: &mut BattleState,
        listener: HookListener,
        slot: HookSlot,
        selected: &[CardHandle],
    ) -> Result<HookResult, KernelError> {
        Sts2Content.resume_hook_choice(state, listener, slot, selected)
    }

    fn enchantment_on_play(
        &self,
        state: &mut BattleState,
        card: CardHandle,
        ctx: &CardPlayContext,
    ) -> Result<(), KernelError> {
        Sts2Content.enchantment_on_play(state, card, ctx)
    }

    fn affliction_on_play(
        &self,
        state: &mut BattleState,
        card: CardHandle,
        ctx: &CardPlayContext,
    ) -> Result<(), KernelError> {
        Sts2Content.affliction_on_play(state, card, ctx)
    }

    fn enchantment_play_count(
        &self,
        state: &BattleState,
        card: CardHandle,
        play_count: i32,
    ) -> Result<i32, KernelError> {
        Sts2Content.enchantment_play_count(state, card, play_count)
    }

    fn enchantment_damage_additive(
        &self,
        state: &BattleState,
        card: CardHandle,
        amount: Dec,
        props: ValueProp,
    ) -> Result<Dec, KernelError> {
        Sts2Content.enchantment_damage_additive(state, card, amount, props)
    }

    fn enchantment_damage_multiplicative(
        &self,
        state: &BattleState,
        card: CardHandle,
        amount: Dec,
        props: ValueProp,
    ) -> Result<Dec, KernelError> {
        Sts2Content.enchantment_damage_multiplicative(state, card, amount, props)
    }

    fn enchantment_should_start_at_bottom(&self, id: EnchantmentId) -> Result<bool, KernelError> {
        Sts2Content.enchantment_should_start_at_bottom(id)
    }

    fn enchantment_modify_shuffle_order(
        &self,
        state: &BattleState,
        card: CardHandle,
        cards: &mut [CardHandle],
        is_initial_shuffle: bool,
    ) -> Result<(), KernelError> {
        Sts2Content.enchantment_modify_shuffle_order(state, card, cards, is_initial_shuffle)
    }

    fn hook_mask_tables(&self) -> Option<&'static HookMaskTableView> {
        Sts2Content.hook_mask_tables()
    }

    fn listener_hook_mask(
        &self,
        state: &BattleState,
        listener: HookListener,
    ) -> Result<HookMask, KernelError> {
        Sts2Content.listener_hook_mask(state, listener)
    }

    fn dispatch_power_hook_resolved(
        &self,
        state: &mut BattleState,
        creature: CreatureHandle,
        _power_idx: usize,
        power: PowerInst,
        _owner_side: CombatSide,
        slot: HookSlot,
        args: &HookArgs<'_>,
    ) -> Result<HookResult, KernelError> {
        if slot == HookSlot::ShouldStopCombatFromEnding {
            self.0.set(self.0.get() + 1);
        }
        Sts2Content.dispatch_power_hook_resolved(state, creature, _power_idx, power, _owner_side, slot, args)
    }

    fn dispatch_hook(
        &self,
        state: &mut BattleState,
        listener: HookListener,
        slot: HookSlot,
        args: &HookArgs<'_>,
    ) -> Result<HookResult, KernelError> {
        if slot == HookSlot::ShouldStopCombatFromEnding {
            self.0.set(self.0.get() + 1);
        }
        Sts2Content.dispatch_hook(state, listener, slot, args)
    }
}

#[test]
fn wahki_queries_the_veto_once_for_discard_choice_after_lethal_hit() {
    let (mut initial, enemies) = build_battle(
        &[(MonsterId::TestSubject, Some("slot_0"))],
        0, GameMode::Standard, &[], &["slot_0"],
    );
    CombatEngine::start_combat(&mut initial, &Sts2Content).unwrap();
    let target = enemies[0];
    let owner = initial.player.creature_handle;
    initial.creature_mut(target).unwrap().current_hp = 1;
    let wah = card_pile::add_generated_card_to_combat(
        &mut initial, &Sts2Content, CardId::WahKi, PileType::Play, CardPilePosition::Bottom, 0, None,
    ).unwrap();
    for id in [CardId::StrikeFool, CardId::DefendFool] {
        card_pile::add_generated_card_to_combat(
            &mut initial, &Sts2Content, id, PileType::Discard, CardPilePosition::Bottom, 0, None,
        ).unwrap();
    }
    let ctx = CardPlayContext {
        card: wah, target: Some(target), result_pile: PileType::Discard,
        is_auto_play: false, play_index: 0, play_count: 1, play_ordinal: 1,
        energy_spent: 1, energy_value: 1, stars_spent: 0, star_value: 0,
    };

    let attack_counter = VetoCounter::default();
    let mut attack_only = initial.clone();
    AttackBuilder::from_card(owner, wah, ctx, Dec::from_i32(3), AttackTargetSpec::Single(target))
        .with_hit_count(2)
        .execute(&mut attack_only, &attack_counter).unwrap();
    assert_eq!(attack_only.creature(target).unwrap().current_hp, 0);

    let card_counter = VetoCounter::default();
    let result = sts2_content::cards::fool::on_play(
        &card_counter, &mut initial, &ctx, &mut SmallVec::new(), 0,
    ).unwrap();
    let choice = result.needs_choice.expect("Wah Ki must request a discard-pile choice");
    assert_eq!((choice.min_count, choice.max_count), (1, 1));
    assert_eq!(choice.candidates.len(), 2);
    assert_eq!(initial.creature(target).unwrap().current_hp, 0);
    let card_count = card_counter.0.get();
    let attack_count = attack_counter.0.get();
    println!("attack only: {attack_count}; Wah Ki including selection: {card_count}");
    assert_eq!(card_count - attack_count, 1, "one veto query for native FromCombatPile");
}
