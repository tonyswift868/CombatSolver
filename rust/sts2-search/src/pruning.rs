use crate::arena::{NodeArena, NodeId};
use crate::eval::{
    ActEndingBossPolicy, BossHpRelief, PostCombatRelicHealProfile, RelicCounterId, RootEvalBaseline,
};
use crate::portfolio::BeamWidthPortfolio;
use hashbrown::{HashMap, HashSet};
use parking_lot::RwLock;
use smallvec::SmallVec;
use std::hash::{Hash, Hasher};
use std::sync::atomic::{AtomicI32, Ordering};
use sts2_kernel::ContentDispatcher;
use sts2_kernel::state::BattleState;
use sts2_types::{
    CardId, CardStaticFlags, PileType, PotionId, PowerStaticFlags, RelicId, RelicStaticFlags,
};

use crate::eval::{
    RareNodeEval, RelicCounterEvaluation, SolverPotionPolicy, SolverTheftPolicy, StoredFastEval,
    weights,
};
use crate::hash::StateHash;
use std::cmp::Ordering as RankOrder;

const PER_NICHE_PARETO_TOP_K: usize = 32;
const NICHE_SLOT_COUNT: usize = 7;

#[derive(Clone, Copy, Debug, Default)]
pub(crate) struct PruneEvaluation {
    pub effective_defense: i16,
    pub board_investment: i32,
    pub setup_score: i32,
    pub optionality_cards: i16,
    pub playable_hand_count: u8,
    pub max_dark_evoke: i32,
    pub total_poison_and_doom: i32,
}

#[derive(Clone, Copy, Debug)]
pub(crate) struct PruneKey {
    node_id: NodeId,
    hash: StateHash,
    signature: u64,
    primary: f64,
    aux: f64,
    has_rollout: bool,
    has_choice: bool,
    rank: u16,
    hp_lost: i16,
    loss_centi: i32,
    player_hp: i16,
    defense: i16,
    enemy_hp: i32,
    enemies: u16,
    death_saves: u8,
    board: i32,
    setup: i32,
    dark: i32,
    poison_doom: i32,
    optionality: i16,
    playable: u8,
    energy: u8,
    potion_mask: u16,
    potion_cost: i16,
    forced_match_mask: u64,
    optional_paid: u8,
    explicit_potions: u8,
    theft_lost: bool,
    forfeits_gold: bool,
    outstanding_stolen: i16,
    growth_credit: i32,
    growth_count: i32,
    relic: RelicCounterEvaluation,
}

impl PruneKey {
    #[allow(clippy::too_many_arguments)]
    pub(crate) fn new(
        node_id: NodeId,
        hash: StateHash,
        root: &RootEvalBaseline,
        f: &StoredFastEval,
        rare: RareNodeEval,
        features: PruneEvaluation,
        turn: u8,
        primary: f64,
        rank: u16,
        aux: f64,
        has_rollout: bool,
        has_choice: bool,
        potion_count: u8,
        explicit_potions: u8,
        optional_paid: u8,
        potion_mask: u16,
        potion_cost: i16,
        forced_used_mask: u64,
    ) -> Self {
        let energy = f.energy.clamp(0, i16::from(u8::MAX)) as u8;
        let optionality =
            (i32::from(energy) + i32::from(f.stars.max(0)) + i32::from(features.optionality_cards))
                .clamp(0, i32::from(i16::MAX)) as i16;
        let max_hp_delta = root.initial_player_max_hp - i32::from(f.player_max_hp);
        let forfeits_gold = f.forfeits_gold();
        let theft_lost = forfeits_gold || (f.won() && f.outstanding_stolen > 0);
        let signature = tactical_signature(
            root,
            f,
            rare,
            features,
            turn,
            energy,
            optionality,
            potion_count,
            potion_mask,
            max_hp_delta,
            theft_lost,
        );
        Self {
            node_id,
            hash,
            signature,
            primary,
            aux,
            has_rollout,
            has_choice,
            rank,
            hp_lost: f.cumulative_hp_lost,
            loss_centi: effective_loss_centi(
                root,
                f,
                max_hp_delta,
                rare.potion_inventory_credit_hp,
            ),
            player_hp: f.player_hp,
            defense: features.effective_defense,
            enemy_hp: f.enemy_hp,
            enemies: u16::from(f.alive_enemy_count) + u16::from(f.reviving_enemy_count),
            death_saves: f.death_save_use_count,
            board: features.board_investment,
            setup: features.setup_score,
            dark: features.max_dark_evoke,
            poison_doom: features.total_poison_and_doom,
            optionality,
            playable: features.playable_hand_count,
            energy,
            potion_mask,
            potion_cost,
            forced_match_mask: forced_used_mask & root.all_forced_potion_mask,
            optional_paid,
            explicit_potions,
            theft_lost,
            forfeits_gold,
            outstanding_stolen: f.outstanding_stolen,
            growth_credit: rare.growth_hp_credit,
            growth_count: rare.growth_reward_count,
            relic: rare.relic_eval,
        }
    }

    fn tie_cmp(&self, b: &Self) -> RankOrder {
        cmp_ties(
            (
                self.hp_lost,
                self.enemy_hp,
                self.has_choice,
                self.aux,
                self.hash,
            ),
            (b.hp_lost, b.enemy_hp, b.has_choice, b.aux, b.hash),
        )
        .then_with(|| self.node_id.cmp(&b.node_id))
    }

    fn primary_cmp(&self, b: &Self) -> RankOrder {
        b.rank
            .cmp(&self.rank)
            .then_with(|| b.primary.total_cmp(&self.primary))
            .then_with(|| self.tie_cmp(b))
    }

    fn investment(&self) -> i64 {
        i64::from(self.board) * 16_000 + i64::from(self.setup) * 18_000
    }

    fn combo(&self) -> i32 {
        i32::from(self.optionality) + i32::from(self.playable) + i32::from(self.energy.min(6))
    }

    fn theft_cmp(&self, b: &Self) -> RankOrder {
        let permanent = |k: &Self| {
            if k.theft_lost {
                k.outstanding_stolen
            } else {
                0
            }
        };
        (self.theft_lost, self.forfeits_gold, permanent(self)).cmp(&(
            b.theft_lost,
            b.forfeits_gold,
            permanent(b),
        ))
    }
}

fn compare_sidecar(a_has: bool, b_has: bool, a: f64, b: f64) -> RankOrder {
    b_has.cmp(&a_has).then_with(|| {
        if a_has && b_has {
            b.total_cmp(&a)
        } else {
            RankOrder::Equal
        }
    })
}

fn effective_loss_centi(
    root: &RootEvalBaseline,
    f: &StoredFastEval,
    max_hp_delta: i32,
    inventory_credit: i32,
) -> i32 {
    let hp = i32::from(f.player_hp);
    let max_hp = i32::from(f.player_max_hp).max(1);
    let raw_loss = if root.initial_player_max_hp > 0 {
        let heal = root.post_combat_relic_heal;
        let projected = if hp <= 0 {
            0
        } else if f.won() {
            heal.monotone_heal_for(hp, max_hp)
        } else if heal.wounded_heal > 0
            && f.death_save_use_count == 0
            && hp >= (max_hp / 4).clamp(4, 12)
            && root
                .active_relic_targets
                .iter()
                .any(|t| t.id == RelicCounterId::MeatOnTheBone)
        {
            (heal.heal_for(hp, max_hp) - heal.monotone_heal_for(hp, max_hp)).max(0)
        } else {
            0
        };
        root.initial_player_hp - hp - projected.min((max_hp - hp).max(0))
    } else {
        i32::from(f.cumulative_hp_lost) - i32::from(f.recovered_hp)
    };
    let max_hp_value = if root.boss_hp_relief == BossHpRelief::RunEnding {
        0
    } else if max_hp_delta >= 0 {
        max_hp_delta * weights::MAX_HP_LOSS_WEIGHT_CENTI
    } else if root.ignore_long_term_rewards {
        0
    } else {
        -(-max_hp_delta - i32::from(f.feed_count) * root.feed_max_hp_per_kill).max(0)
            * weights::MAX_HP_GAIN_WEIGHT_CENTI
    };
    (raw_loss + i32::from(f.death_save_hp_restored.max(0)))
        * ActEndingBossPolicy::persistent_hp_scale(root.boss_hp_relief)
        + max_hp_value
        - inventory_credit * weights::HP_FIXED_SCALE
}

// HotBeamRetention.ComputeTacticalSignature. Only retention features define equivalence.
#[allow(clippy::too_many_arguments)]
fn tactical_signature(
    root: &RootEvalBaseline,
    f: &StoredFastEval,
    rare: RareNodeEval,
    v: PruneEvaluation,
    turn: u8,
    energy: u8,
    optionality: i16,
    potion_count: u8,
    potion_mask: u16,
    max_hp_delta: i32,
    theft_lost: bool,
) -> u64 {
    fn mix(mut bits: u64) -> u64 {
        bits = bits.wrapping_add(0x9e37_79b9_7f4a_7c15);
        bits = (bits ^ (bits >> 30)).wrapping_mul(0xbf58_476d_1ce4_e5b9);
        bits = (bits ^ (bits >> 27)).wrapping_mul(0x94d0_49bb_1331_11eb);
        bits ^ (bits >> 31)
    }
    let word32 = |a: i32, b: i32| u64::from(a as u32) | (u64::from(b as u32) << 32);
    let w0 = u64::from(turn)
        | (u64::from(potion_mask) << 8)
        | (u64::from(potion_count) << 24)
        | (u64::from(f.death_save_use_count) << 32)
        | (u64::from(f.alive_enemy_count) << 40)
        | (u64::from(f.reviving_enemy_count) << 48)
        | (u64::from(energy) << 56);
    let w1 = word32(i32::from(f.cumulative_hp_lost), i32::from(f.recovered_hp));
    let w2 = word32(i32::from(f.player_hp), f.enemy_hp);
    let w3 = u64::from(max_hp_delta as u16)
        | (u64::from(v.effective_defense as u16) << 16)
        | (u64::from(optionality as u16) << 32)
        | (u64::from(v.playable_hand_count) << 48);
    let w4 = word32(v.setup_score, v.board_investment)
        ^ u64::from(rare.potion_inventory_credit_hp as u32).wrapping_mul(0x9e37_79b9_7f4a_7c15);
    let w5 = word32(v.max_dark_evoke, v.total_poison_and_doom);
    let mut hash = [w0, w1, w2, w3, w4, w5]
        .into_iter()
        .fold(0xd1b5_4a32_d192_ed03, |hash, word| mix(hash ^ word));
    if root.theft_policy == SolverTheftPolicy::PreserveResources {
        let theft = u64::from(f.outstanding_stolen as u16)
            | (u64::from(f.forfeits_gold()) << 16)
            | (u64::from(theft_lost) << 17);
        hash = mix(hash ^ theft);
    }
    if !root.ignore_long_term_rewards && root.effective_has_growth_targets {
        let growth = u64::from(rare.growth_hp_credit as u16)
            | (u64::from(rare.growth_reward_count as u16) << 16)
            | (u64::from(f.alchemize_count) << 32)
            | (u64::from(f.feed_count) << 40);
        hash = mix(hash ^ growth);
    }
    if !root.active_relic_targets.is_empty() {
        let relic = rare.relic_eval;
        let word = u64::from(relic.satisfied_mask as u16)
            | (u64::from(relic.distance as u16) << 16)
            | (u64::from(relic.satisfied_priority as u16) << 32)
            | (u64::from(relic.hp_credit as u16) << 48);
        hash = mix(hash ^ word);
    }
    if hash == 0 { 1 } else { hash }
}

pub(crate) trait PruneSource: Sync {
    fn build_prune_entry(
        &self,
        id: NodeId,
        root: &RootEvalBaseline,
        use_rollout_scores: bool,
    ) -> PruneKey;
    fn potion_count(&self, id: NodeId, root: &RootEvalBaseline) -> u8;
    fn outcome_rank(&self, id: NodeId, root: &RootEvalBaseline, use_rollout: bool) -> u16;
    fn explicit_potion_count(&self, id: NodeId) -> u8;
    fn beam_score(&self, id: NodeId, use_rollout_scores: bool) -> f64;
    fn tie_break_fields(&self, id: NodeId) -> TieBreakFields;
}

// HotBeamRetention.ComputePotionBucketIndex uses optional paid and forced potions.
pub(crate) fn potion_bucket_count(
    root: &RootEvalBaseline,
    total: u8,
    paid: u8,
    explicit: u8,
    forced_used_mask: u64,
) -> u8 {
    if root.initial_player_max_hp <= 0 {
        return if paid > 0 { paid } else { total };
    }
    let count =
        paid.saturating_add((forced_used_mask & root.all_forced_potion_mask).count_ones() as u8);
    if count == 0
        && explicit > 0
        && root.effective_potion_policy == SolverPotionPolicy::RequireAtLeastOne
    {
        1
    } else {
        count
    }
}

impl PruneSource for NodeArena {
    fn build_prune_entry(
        &self,
        id: NodeId,
        root: &RootEvalBaseline,
        use_rollout_scores: bool,
    ) -> PruneKey {
        let n = self.get(id);
        let features = PruneEvaluation {
            effective_defense: n.effective_defense,
            board_investment: n.board_investment,
            setup_score: n.setup_score,
            optionality_cards: n.optionality_cards,
            playable_hand_count: n.playable_hand_count,
            max_dark_evoke: n.max_dark_evoke,
            total_poison_and_doom: n.total_poison_and_doom,
        };
        PruneKey::new(
            id,
            n.state_hash,
            root,
            &n.fast_eval,
            self.rare_eval(id),
            features,
            n.turn.clamp(0, i16::from(u8::MAX)) as u8,
            self.beam_score(id, use_rollout_scores),
            n.outcome_rank(use_rollout_scores, root.theft_policy),
            n.rollout_score,
            n.has_rollout_score(),
            n.has_choice_lookahead(),
            n.potion_count,
            n.explicit_potion_count,
            n.optional_paid_potion_count,
            n.used_potion_slot_mask,
            n.potion_strategic_cost,
            n.forced_used_mask,
        )
    }

    fn potion_count(&self, id: NodeId, root: &RootEvalBaseline) -> u8 {
        let n = self.get(id);
        potion_bucket_count(
            root,
            n.potion_count,
            n.optional_paid_potion_count,
            n.explicit_potion_count,
            n.forced_used_mask,
        )
    }

    fn outcome_rank(&self, id: NodeId, root: &RootEvalBaseline, use_rollout: bool) -> u16 {
        self.get(id).outcome_rank(use_rollout, root.theft_policy)
    }

    fn explicit_potion_count(&self, id: NodeId) -> u8 {
        self.get(id).explicit_potion_count
    }

    fn beam_score(&self, id: NodeId, use_rollout_scores: bool) -> f64 {
        let n = self.get(id);
        if use_rollout_scores {
            n.effective_turn_boundary_score()
        } else {
            n.beam_rank_score_or_base()
        }
    }

    fn tie_break_fields(&self, id: NodeId) -> TieBreakFields {
        let n = self.get(id);
        (
            n.fast_eval.cumulative_hp_lost,
            n.fast_eval.enemy_hp,
            n.has_choice_lookahead(),
            n.choice_lookahead_score().unwrap_or(f64::NEG_INFINITY),
            n.state_hash,
        )
    }
}

#[derive(Clone, Copy, Debug, Default)]
struct SignatureGroup {
    selected: u8,
    lane_len: u8,
    lane_best: [usize; 3],
}

#[derive(Clone, Debug, Default)]
struct BucketPruneScratch {
    nodes: Vec<NodeId>,
    out: Vec<(f64, NodeId)>,
    keys: Vec<PruneKey>,
    order: Vec<usize>,
    marks: Vec<u8>,
    signature_groups: HashMap<u64, usize>,
    group_for: Vec<usize>,
    groups: Vec<SignatureGroup>,
    selected: Vec<usize>,
    lane_order: Vec<usize>,
}

#[derive(Clone, Debug, Default)]
pub struct PruneScratch {
    buckets: [BucketPruneScratch; 4],
    ranked: Vec<NodeId>,
    merged: Vec<(f64, NodeId)>,
}

#[derive(Clone, Copy, Default)]
pub(crate) struct RetentionOptions<'a> {
    pub continuation_key: Option<&'a ContinuationKey<'a>>,
    pub relaxed_potion_turn: Option<i32>,
}

pub(crate) type ContinuationKey<'a> = dyn Fn(NodeId) -> PackedContinuation<'a> + Sync + 'a;

#[derive(Clone, Copy, Eq, PartialEq)]
pub(crate) struct PackedContinuation<'a> {
    pub hash: StateHash,
    pub bytes: &'a [u8],
    pub used_potion_slots: u16,
    pub forced_uses: u64,
}

impl Hash for PackedContinuation<'_> {
    fn hash<H: Hasher>(&self, state: &mut H) {
        self.hash.hash(state);
        self.used_potion_slots.hash(state);
        self.forced_uses.hash(state);
    }
}

/// Compile-time full-catalog healing/growth closure certification computed in `< 1 µs` from static metadata.
/// Certifies exact zero-heal / bounded-heal upper bounds on any vanilla combat root, powering sound
/// certified-incumbent HP pruning (`is_pruned_by_certified_incumbent`).
#[derive(Clone, Copy, Debug, Default, Eq, PartialEq)]
pub struct ClosureCertificate {
    pub healing_certified: bool,
    pub max_in_combat_heal: i32,
    pub post_combat_relic_heal: PostCombatRelicHealProfile,
    pub growth_certified_zero: bool,
    pub max_growth_credit: i32,
}

impl ClosureCertificate {
    pub fn certify(state: &BattleState, content: &dyn ContentDispatcher) -> Self {
        let mut healing_certified = true;
        let mut max_in_combat_heal = 0i32;
        let mut growth_certified_zero = true;

        // Check active relics
        for r in &state.player.relics {
            if r.is_melted {
                continue;
            }
            let Ok(meta) = content.relic_meta(r.id) else {
                healing_certified = false;
                growth_certified_zero = false;
                break;
            };
            if meta.flags.contains(RelicStaticFlags::HAS_GROWTH) {
                growth_certified_zero = false;
            }
            if meta.flags.contains(RelicStaticFlags::MAY_HEAL) {
                // BurningBlood, BlackBlood, MeatOnTheBone only heal post-combat;
                // other MAY_HEAL relics may heal during combat so conservatively uncertify.
                if !matches!(
                    r.id,
                    RelicId::BurningBlood | RelicId::BlackBlood | RelicId::MeatOnTheBone
                ) {
                    healing_certified = false;
                }
            }
        }

        // Check potion slots
        if healing_certified || growth_certified_zero {
            for slot in &state.player.potion_slots {
                let Some(pid) = *slot else { continue };
                let Ok(meta) = content.potion_meta(pid) else {
                    healing_certified = false;
                    growth_certified_zero = false;
                    break;
                };
                if meta.may_heal || pid == PotionId::FruitJuice {
                    healing_certified = false;
                }
                // Card/potion generators can produce healing or growth cards dynamically.
                if matches!(
                    pid,
                    PotionId::EntropicBrew
                        | PotionId::AttackPotion
                        | PotionId::ColorlessPotion
                        | PotionId::DistilledChaos
                ) {
                    healing_certified = false;
                    growth_certified_zero = false;
                }
            }
        }

        // Check active creature powers
        if healing_certified || growth_certified_zero {
            for cr in &state.creatures {
                for pw in &cr.powers {
                    let Ok(meta) = content.power_meta(pw.id) else {
                        healing_certified = false;
                        growth_certified_zero = false;
                        break;
                    };
                    if meta.flags.contains(PowerStaticFlags::MAY_HEAL) {
                        healing_certified = false;
                    }
                    if meta.flags.contains(PowerStaticFlags::HAS_GROWTH) {
                        growth_certified_zero = false;
                    }
                }
            }
        }

        // Check live cards across hand/draw/discard/play
        if healing_certified || growth_certified_zero {
            for card in &state.cards {
                if card.removed_from_state || card.pile == PileType::Exhaust {
                    continue;
                }
                let Ok(meta) = content.card_meta(card.id) else {
                    healing_certified = false;
                    growth_certified_zero = false;
                    break;
                };
                if meta.flags.contains(CardStaticFlags::MAY_HEAL) {
                    // Self-contained non-exhausting heal or unknown upper bound
                    healing_certified = false;
                }
                if meta.flags.contains(CardStaticFlags::HAS_GROWTH) {
                    growth_certified_zero = false;
                }
                // Card generation cards can generate healing/growth cards
                if matches!(
                    card.id,
                    CardId::Alchemize
                        | CardId::CreativeAi
                        | CardId::HelloWorld
                        | CardId::Discovery
                        | CardId::WhiteNoise
                        | CardId::Distraction
                        | CardId::InfernalBlade
                ) {
                    healing_certified = false;
                    growth_certified_zero = false;
                }
            }
        }

        if !healing_certified {
            max_in_combat_heal = i32::MAX;
        }

        Self {
            healing_certified,
            max_in_combat_heal,
            post_combat_relic_heal: PostCombatRelicHealProfile::from_state(state),
            growth_certified_zero,
            max_growth_credit: 0,
        }
    }

    #[inline]
    pub fn max_possible_healing_credit(&self, player_hp: i32, player_max_hp: i32) -> i32 {
        if !self.healing_certified {
            return i32::MAX;
        }
        let headroom = (player_max_hp - player_hp).max(0);
        let post_heal = self.post_combat_relic_heal.unconditional_heal.max(0)
            + self.post_combat_relic_heal.wounded_heal.max(0);
        (self.max_in_combat_heal.saturating_add(post_heal)).min(headroom + post_heal)
    }
}

#[derive(Clone, Copy, Debug, Default, Eq, PartialEq, Hash)]
pub struct PrimaryIncumbentBucket {
    pub potions: u16,
    pub forfeits_gold: bool,
}

#[derive(Clone, Copy, Debug, Default, Eq, PartialEq)]
pub struct PrimarySearchIncumbent {
    pub strategic_hp_deficit: i32,
    pub combat_ended_turn: i32,
    pub potion_strategic_cost: i32,
}

/// Shared thread-safe incumbent table across waves and portfolio members.
/// Includes an atomic fast-path for zero-potion certified bounds.
pub struct PrimaryIncumbentTable {
    bounds: RwLock<HashMap<PrimaryIncumbentBucket, PrimarySearchIncumbent, ahash::RandomState>>,
    fast_zero_potion_deficit: AtomicI32,
    pub branches_pruned: AtomicI32,
}

impl Default for PrimaryIncumbentTable {
    fn default() -> Self {
        Self::new()
    }
}

impl PrimaryIncumbentTable {
    pub fn new() -> Self {
        Self {
            bounds: RwLock::new(HashMap::with_hasher(ahash::RandomState::with_seeds(
                11, 22, 33, 44,
            ))),
            fast_zero_potion_deficit: AtomicI32::new(i32::MAX),
            branches_pruned: AtomicI32::new(0),
        }
    }

    #[inline]
    pub fn fast_zero_potion_bound(&self) -> i32 {
        self.fast_zero_potion_deficit.load(Ordering::Relaxed)
    }

    pub fn tighten(
        &self,
        bucket: PrimaryIncumbentBucket,
        candidate: PrimarySearchIncumbent,
    ) -> bool {
        let mut w = self.bounds.write();
        if let Some(cur) = w.get(&bucket) {
            if candidate.strategic_hp_deficit > cur.strategic_hp_deficit
                || (candidate.strategic_hp_deficit == cur.strategic_hp_deficit
                    && candidate.combat_ended_turn >= cur.combat_ended_turn)
            {
                return false;
            }
        }
        w.insert(bucket, candidate);
        if bucket.potions == 0 && !bucket.forfeits_gold {
            self.fast_zero_potion_deficit
                .fetch_min(candidate.strategic_hp_deficit, Ordering::Relaxed);
        }
        true
    }

    pub fn try_get(&self, bucket: PrimaryIncumbentBucket) -> Option<PrimarySearchIncumbent> {
        self.bounds.read().get(&bucket).copied()
    }
}

/// Wave-frozen certified centi-HP incumbent bound matching `HotIncumbentBound` (`HotEvaluator.cs`).
/// Snapshotted once before each wave so DOP=1 and DOP=N make identical pruning decisions while
/// preserving `(V, NetPersistentHpDeltaCenti, Turn)` tie-break priority.
#[derive(Clone, Copy, Debug, Default, Eq, PartialEq)]
pub struct FrozenIncumbentBound {
    pub has_certified_zero_potion_bound: bool,
    pub best_zero_potion_hp_delta_centi: i32,
    pub best_zero_potion_end_turn: i32,
    pub has_certified_overall_bound: bool,
    pub best_overall_value_centi: i64,
    pub best_overall_hp_delta_centi: i32,
    pub best_overall_end_turn: i32,
}

impl FrozenIncumbentBound {
    #[allow(clippy::too_many_arguments)]
    #[inline]
    pub fn tighten(
        &mut self,
        root: &RootEvalBaseline,
        won: bool,
        death_save_use_count: i32,
        net_hp_delta_centi: i32,
        net_potion_cost_centi: i32,
        optional_paid_count: usize,
        explicit_potion_count: usize,
        end_turn: i32,
        outstanding_stolen: i32,
        forfeits_gold: bool,
        theft_preserve_resources: bool,
    ) -> bool {
        if !won
            || root.has_any_heal_or_unknown_generation
            || root.effective_has_growth_targets
            || !root.effective_growth_budgets.is_zero()
            || !root.active_relic_targets.is_empty()
            || root.all_forced_potion_mask != 0
            || (theft_preserve_resources && (outstanding_stolen > 0 || forfeits_gold))
            || death_save_use_count > 0
        {
            return false;
        }
        let mut changed = false;
        if optional_paid_count == 0 && explicit_potion_count == 0 {
            if !self.has_certified_zero_potion_bound
                || net_hp_delta_centi > self.best_zero_potion_hp_delta_centi
                || (net_hp_delta_centi == self.best_zero_potion_hp_delta_centi
                    && end_turn < self.best_zero_potion_end_turn)
            {
                self.has_certified_zero_potion_bound = true;
                self.best_zero_potion_hp_delta_centi = net_hp_delta_centi;
                self.best_zero_potion_end_turn = end_turn;
                changed = true;
            }
        }
        let v_centi = (net_hp_delta_centi as i64) - (net_potion_cost_centi as i64);
        if !self.has_certified_overall_bound
            || v_centi > self.best_overall_value_centi
            || (v_centi == self.best_overall_value_centi
                && net_hp_delta_centi > self.best_overall_hp_delta_centi)
            || (v_centi == self.best_overall_value_centi
                && net_hp_delta_centi == self.best_overall_hp_delta_centi
                && end_turn < self.best_overall_end_turn)
        {
            self.has_certified_overall_bound = true;
            self.best_overall_value_centi = v_centi;
            self.best_overall_hp_delta_centi = net_hp_delta_centi;
            self.best_overall_end_turn = end_turn;
            changed = true;
        }
        changed
    }

    #[allow(clippy::too_many_arguments)]
    #[inline]
    pub fn is_pruned(
        &self,
        cert: &ClosureCertificate,
        root: &RootEvalBaseline,
        player_hp: i32,
        player_max_hp: i32,
        death_save_hp_restored: i32,
        death_save_use_count: i32,
        feed_count: u8,
        won: bool,
        player_dead: bool,
        turn: i32,
        optional_paid_count: usize,
        explicit_potion_count: usize,
        net_potion_cost_centi: i32,
        theft_preserve_resources: bool,
    ) -> bool {
        if !cert.healing_certified
            || !cert.growth_certified_zero
            || root.has_any_heal_or_unknown_generation
            || root.effective_has_growth_targets
            || !root.effective_growth_budgets.is_zero()
            || !root.active_relic_targets.is_empty()
            || root.all_forced_potion_mask != 0
            || theft_preserve_resources
            || player_dead
        {
            return false;
        }
        let max_post_combat_heal = root
            .post_combat_relic_heal
            .monotone_heal_for(player_hp, player_max_hp);
        let upper_bound_hp_delta_centi = ActEndingBossPolicy::compute_net_persistent_hp_delta_centi(
            player_hp,
            max_post_combat_heal,
            root.initial_player_hp,
            player_max_hp,
            root.initial_player_max_hp,
            death_save_hp_restored,
            root.max_terminal_potion_credit_hp,
            root.boss_hp_relief,
            root.ignore_long_term_rewards,
            i32::from(feed_count) * root.feed_max_hp_per_kill,
        );

        if optional_paid_count == 0
            && explicit_potion_count == 0
            && self.has_certified_zero_potion_bound
        {
            if death_save_use_count > 0 {
                return true;
            }
            if upper_bound_hp_delta_centi < self.best_zero_potion_hp_delta_centi {
                return true;
            }
            if upper_bound_hp_delta_centi == self.best_zero_potion_hp_delta_centi
                && !won
                && turn > self.best_zero_potion_end_turn
            {
                return true;
            }
        }

        if self.has_certified_overall_bound {
            if death_save_use_count > 0 {
                return true;
            }
            let upper_bound_value_centi =
                (upper_bound_hp_delta_centi as i64) - (net_potion_cost_centi as i64);
            if upper_bound_value_centi < self.best_overall_value_centi {
                return true;
            }
            if upper_bound_value_centi == self.best_overall_value_centi {
                if upper_bound_hp_delta_centi < self.best_overall_hp_delta_centi {
                    return true;
                }
                if upper_bound_hp_delta_centi == self.best_overall_hp_delta_centi
                    && !won
                    && turn > self.best_overall_end_turn
                {
                    return true;
                }
            }
        }

        false
    }
}

/// Sound certified-incumbent HP lower-bound pruning.
/// Returns `true` when `node` cannot possibly beat the already witnessed victory under `ClosureCertificate`.
#[allow(clippy::too_many_arguments)]
#[inline]
pub fn is_pruned_by_certified_incumbent(
    cert: &ClosureCertificate,
    root: &RootEvalBaseline,
    table: &PrimaryIncumbentTable,
    cumulative_hp_lost: i32,
    player_hp: i32,
    player_max_hp: i32,
    initial_player_max_hp: i32,
    death_save_hp_restored: i32,
    death_save_use_count: i32,
    potions_used: u16,
    turn: i32,
    relief: BossHpRelief,
) -> bool {
    if !cert.healing_certified
        || !cert.growth_certified_zero
        || death_save_use_count > 0
        || root.all_forced_potion_mask != 0
        || root.effective_has_growth_targets
        || !root.effective_growth_budgets.is_zero()
    {
        return false;
    }
    let has_relic_targets = !root.active_relic_targets.is_empty();
    if has_relic_targets
        && root
            .active_relic_targets
            .iter()
            .any(|t| t.hp_allowance > 0 || t.id == RelicCounterId::MeatOnTheBone)
    {
        return false;
    }
    let max_heal = cert.max_possible_healing_credit(player_hp, player_max_hp);
    if max_heal == i32::MAX {
        return false;
    }
    let max_hp_deficit = (initial_player_max_hp - player_max_hp).max(0);
    let hp_lower_bound = ActEndingBossPolicy::strategic_hp_deficit(
        cumulative_hp_lost,
        max_hp_deficit,
        max_heal,
        relief,
        death_save_hp_restored,
    );

    if potions_used == 0 && !has_relic_targets {
        let bound = table.fast_zero_potion_bound();
        if bound < i32::MAX && hp_lower_bound > bound {
            table.branches_pruned.fetch_add(1, Ordering::Relaxed);
            return true;
        }
    }

    if let Some(inc) = table.try_get(PrimaryIncumbentBucket {
        potions: potions_used,
        forfeits_gold: false,
    }) {
        if hp_lower_bound > inc.strategic_hp_deficit
            || (!has_relic_targets
                && hp_lower_bound == inc.strategic_hp_deficit
                && turn > inc.combat_ended_turn)
        {
            table.branches_pruned.fetch_add(1, Ordering::Relaxed);
            return true;
        }
    }
    false
}

/// Multi-lane Beam Retention Policy matching `CombatBeamSolver.BeamRetentionPolicy.cs` + `.Ranking.cs`.
pub struct BeamRetentionPolicy;

impl BeamRetentionPolicy {
    #[inline]
    pub fn feasible_potion_use_quotas(limit: usize) -> (usize, usize) {
        if limit < 4 {
            (1, limit.saturating_sub(1))
        } else {
            let used = (limit / 3).max(2);
            (used, limit.saturating_sub(used))
        }
    }

    #[allow(clippy::too_many_arguments)]
    pub fn prune_wave(
        arena: &mut NodeArena,
        candidates: &[NodeId],
        beam_width: usize,
        potion_free_beam_width: Option<usize>,
        potion_beam_width: Option<usize>,
        root: &RootEvalBaseline,
        second_rank_band: bool,
        aggressive_power_commitment: bool,
    ) -> Vec<NodeId> {
        Self::prune_wave_with_potion_bias(
            arena,
            candidates,
            beam_width,
            potion_free_beam_width,
            potion_beam_width,
            root,
            second_rank_band,
            aggressive_power_commitment,
            false,
        )
    }

    #[allow(clippy::too_many_arguments)]
    pub fn prune_wave_with_potion_bias(
        arena: &mut NodeArena,
        candidates: &[NodeId],
        beam_width: usize,
        potion_free_beam_width: Option<usize>,
        potion_beam_width: Option<usize>,
        root: &RootEvalBaseline,
        second_rank_band: bool,
        aggressive_power_commitment: bool,
        prefer_potion_buckets: bool,
    ) -> Vec<NodeId> {
        Self::prune_wave_full(
            arena,
            candidates,
            beam_width,
            potion_free_beam_width,
            potion_beam_width,
            root,
            second_rank_band,
            aggressive_power_commitment,
            prefer_potion_buckets,
            false,
            false,
        )
    }

    #[allow(clippy::too_many_arguments)]
    pub fn prune_wave_with_potion_bias_into(
        arena: &NodeArena,
        candidates: &[NodeId],
        beam_width: usize,
        potion_free_beam_width: Option<usize>,
        potion_beam_width: Option<usize>,
        root: &RootEvalBaseline,
        second_rank_band: bool,
        aggressive_power_commitment: bool,
        prefer_potion_buckets: bool,
        pool: Option<&rayon::ThreadPool>,
        out: &mut Vec<NodeId>,
        scratch: &mut PruneScratch,
    ) {
        Self::prune_wave_full_into(
            arena,
            candidates,
            beam_width,
            potion_free_beam_width,
            potion_beam_width,
            root,
            second_rank_band,
            aggressive_power_commitment,
            prefer_potion_buckets,
            false,
            false,
            pool,
            out,
            scratch,
        );
    }

    #[allow(clippy::too_many_arguments)]
    pub fn prune_wave_with_rollout(
        arena: &mut NodeArena,
        candidates: &[NodeId],
        beam_width: usize,
        potion_free_beam_width: Option<usize>,
        potion_beam_width: Option<usize>,
        root: &RootEvalBaseline,
        second_rank_band: bool,
        aggressive_power_commitment: bool,
        prefer_potion_buckets: bool,
        use_rollout_scores: bool,
    ) -> Vec<NodeId> {
        Self::prune_wave_full(
            arena,
            candidates,
            beam_width,
            potion_free_beam_width,
            potion_beam_width,
            root,
            second_rank_band,
            aggressive_power_commitment,
            prefer_potion_buckets,
            true,
            use_rollout_scores,
        )
    }

    #[allow(clippy::too_many_arguments)]
    pub fn prune_wave_with_rollout_into(
        arena: &NodeArena,
        candidates: &[NodeId],
        beam_width: usize,
        potion_free_beam_width: Option<usize>,
        potion_beam_width: Option<usize>,
        root: &RootEvalBaseline,
        second_rank_band: bool,
        aggressive_power_commitment: bool,
        prefer_potion_buckets: bool,
        use_rollout_scores: bool,
        pool: Option<&rayon::ThreadPool>,
        out: &mut Vec<NodeId>,
        scratch: &mut PruneScratch,
    ) {
        Self::prune_wave_full_into(
            arena,
            candidates,
            beam_width,
            potion_free_beam_width,
            potion_beam_width,
            root,
            second_rank_band,
            aggressive_power_commitment,
            prefer_potion_buckets,
            true,
            use_rollout_scores,
            pool,
            out,
            scratch,
        );
    }

    #[allow(clippy::too_many_arguments)]
    pub fn prune_wave_full(
        arena: &mut NodeArena,
        candidates: &[NodeId],
        beam_width: usize,
        potion_free_beam_width: Option<usize>,
        potion_beam_width: Option<usize>,
        root: &RootEvalBaseline,
        second_rank_band: bool,
        aggressive_power_commitment: bool,
        prefer_potion_buckets: bool,
        is_turn_boundary: bool,
        use_rollout_scores: bool,
    ) -> Vec<NodeId> {
        let mut scratch = PruneScratch::default();
        let mut out = Vec::new();
        Self::prune_wave_full_into(
            arena,
            candidates,
            beam_width,
            potion_free_beam_width,
            potion_beam_width,
            root,
            second_rank_band,
            aggressive_power_commitment,
            prefer_potion_buckets,
            is_turn_boundary,
            use_rollout_scores,
            None,
            &mut out,
            &mut scratch,
        );
        out
    }

    #[allow(clippy::too_many_arguments)]
    pub fn prune_wave_full_into(
        arena: &NodeArena,
        candidates: &[NodeId],
        beam_width: usize,
        potion_free_beam_width: Option<usize>,
        potion_beam_width: Option<usize>,
        root: &RootEvalBaseline,
        second_rank_band: bool,
        aggressive_power_commitment: bool,
        prefer_potion_buckets: bool,
        is_turn_boundary: bool,
        use_rollout_scores: bool,
        pool: Option<&rayon::ThreadPool>,
        selected: &mut Vec<NodeId>,
        scratch: &mut PruneScratch,
    ) {
        Self::prune_with_source_into(
            arena,
            candidates,
            beam_width,
            potion_free_beam_width,
            potion_beam_width,
            root,
            second_rank_band,
            aggressive_power_commitment,
            prefer_potion_buckets,
            is_turn_boundary,
            use_rollout_scores,
            RetentionOptions::default(),
            pool,
            selected,
            scratch,
        );
    }

    #[allow(clippy::too_many_arguments)]
    pub(crate) fn prune_with_source_into<S: PruneSource>(
        source: &S,
        candidates: &[NodeId],
        beam_width: usize,
        potion_free_beam_width: Option<usize>,
        potion_beam_width: Option<usize>,
        root: &RootEvalBaseline,
        second_rank_band: bool,
        aggressive_power_commitment: bool,
        prefer_potion_buckets: bool,
        is_turn_boundary: bool,
        use_rollout_scores: bool,
        options: RetentionOptions<'_>,
        pool: Option<&rayon::ThreadPool>,
        selected: &mut Vec<NodeId>,
        scratch: &mut PruneScratch,
    ) {
        selected.clear();
        if candidates.is_empty() || beam_width == 0 {
            return;
        }
        let has_explicit_split = potion_free_beam_width.is_some() || potion_beam_width.is_some();
        if candidates.len() <= beam_width && !has_explicit_split {
            selected.extend_from_slice(candidates);
            selected.sort_unstable_by(|&a, &b| {
                cmp_primary_desc(source, a, b, root, use_rollout_scores)
            });
            return;
        }

        let PruneScratch {
            buckets,
            ranked,
            merged,
        } = scratch;

        if has_explicit_split {
            ranked.clear();
            ranked.extend_from_slice(candidates);
            ranked.sort_unstable_by(|&a, &b| {
                cmp_primary_desc(source, a, b, root, use_rollout_scores)
            });
            let free_quota = potion_free_beam_width.unwrap_or(beam_width).min(beam_width);
            let used_quota = potion_beam_width.unwrap_or(beam_width).min(beam_width);
            selected.reserve(beam_width);
            let mut free_taken = 0usize;
            let mut used_taken = 0usize;
            for &nid in ranked.iter() {
                if selected.len() >= beam_width {
                    break;
                }
                if source.explicit_potion_count(nid) == 0 {
                    if free_taken < free_quota {
                        selected.push(nid);
                        free_taken += 1;
                    }
                } else if used_taken < used_quota {
                    selected.push(nid);
                    used_taken += 1;
                }
            }
            if let Some(key) = options.continuation_key {
                let potion_group = |id| usize::from(source.explicit_potion_count(id) > 0);
                let mut groups: [Vec<NodeId>; 2] = Default::default();
                for id in selected.drain(..) {
                    groups[potion_group(id)].push(id);
                }
                for (group_index, group) in groups.iter_mut().enumerate() {
                    let order = ranked
                        .iter()
                        .copied()
                        .filter(|&id| potion_group(id) == group_index);
                    backfill_continuations(group, order, key);
                    selected.append(group);
                }
                selected.sort_unstable_by(|&a, &b| {
                    cmp_primary_desc(source, a, b, root, use_rollout_scores)
                });
            }
            return;
        }

        // Single-pass 4-bucket partitioning by potion count BEFORE per-bucket sorting.
        let mut counts = [0usize; 4];
        for b in 0..4 {
            buckets[b].nodes.clear();
            buckets[b].out.clear();
        }
        for &nid in candidates {
            let b = (source.potion_count(nid, root) as usize).min(3);
            counts[b] += 1;
            buckets[b].nodes.push(nid);
        }
        let bucket_quotas = allocate_potion_bucket_quotas(
            counts,
            beam_width,
            prefer_potion_buckets,
            options.relaxed_potion_turn,
            root.all_forced_potion_mask != 0,
        );
        let active_buckets = (0..4)
            .filter(|&b| !buckets[b].nodes.is_empty() && bucket_quotas[b] > 0)
            .count();

        if let Some(pool) = pool.filter(|_| active_buckets >= 2 && candidates.len() >= 128) {
            let largest_b = (0..4)
                .filter(|&b| !buckets[b].nodes.is_empty() && bucket_quotas[b] > 0)
                .max_by_key(|&b| buckets[b].nodes.len())
                .unwrap_or(0);
            pool.scope(|scope| {
                let mut largest_bucket: Option<(usize, &mut BucketPruneScratch)> = None;
                for (b, bucket) in buckets.iter_mut().enumerate() {
                    let quota = bucket_quotas[b];
                    if bucket.nodes.is_empty() || quota == 0 {
                        continue;
                    }
                    if b == largest_b {
                        largest_bucket = Some((quota, bucket));
                        continue;
                    }
                    scope.spawn(move |_| {
                        select_from_potion_bucket_scratch(
                            source,
                            bucket,
                            quota,
                            b,
                            root,
                            second_rank_band,
                            aggressive_power_commitment,
                            prefer_potion_buckets,
                            is_turn_boundary,
                            use_rollout_scores,
                            options.continuation_key,
                            Some(pool),
                        );
                    });
                }
                if let Some((quota, bucket)) = largest_bucket {
                    select_from_potion_bucket_scratch(
                        source,
                        bucket,
                        quota,
                        largest_b,
                        root,
                        second_rank_band,
                        aggressive_power_commitment,
                        prefer_potion_buckets,
                        is_turn_boundary,
                        use_rollout_scores,
                        options.continuation_key,
                        Some(pool),
                    );
                }
            });
        } else {
            for (b, bucket) in buckets.iter_mut().enumerate() {
                let quota = bucket_quotas[b];
                if bucket.nodes.is_empty() || quota == 0 {
                    continue;
                }
                let single_pool = if active_buckets == 1 { pool } else { None };
                select_from_potion_bucket_scratch(
                    source,
                    bucket,
                    quota,
                    b,
                    root,
                    second_rank_band,
                    aggressive_power_commitment,
                    prefer_potion_buckets,
                    is_turn_boundary,
                    use_rollout_scores,
                    options.continuation_key,
                    single_pool,
                );
            }
        }

        merged.clear();
        merged.reserve(beam_width);
        for bucket in buckets.iter() {
            merged.extend_from_slice(&bucket.out);
        }
        // Deterministic canonical order across buckets so subsequent waves are DOP-invariant.
        merged.sort_unstable_by(|&(sa, a), &(sb, b)| {
            source
                .outcome_rank(b, root, use_rollout_scores)
                .cmp(&source.outcome_rank(a, root, use_rollout_scores))
                .then_with(|| sb.total_cmp(&sa))
                .then_with(|| tie_break_deterministic(source, a, b))
        });
        selected.reserve(merged.len());
        for &(_score, nid) in merged.iter() {
            #[cfg(debug_assertions)]
            debug_assert_eq!(
                _score.to_bits(),
                source.beam_score(nid, use_rollout_scores).to_bits()
            );
            selected.push(nid);
        }
    }
}

#[inline]
fn node_beam_score<S: PruneSource>(source: &S, id: NodeId, use_rollout_scores: bool) -> f64 {
    source.beam_score(id, use_rollout_scores)
}

// HotBeamRetention.TieBreakDeterministic compares the low word first.
#[inline]
fn cmp_retention_hash(a: crate::hash::StateHash, b: crate::hash::StateHash) -> std::cmp::Ordering {
    let (a_hi, a_lo) = a.parts();
    let (b_hi, b_lo) = b.parts();
    (a_lo, a_hi).cmp(&(b_lo, b_hi))
}

type TieBreakFields = (i16, i32, bool, f64, StateHash);

fn cmp_ties(a: TieBreakFields, b: TieBreakFields) -> RankOrder {
    let (a_loss, a_enemy, a_has, a_choice, a_hash) = a;
    let (b_loss, b_enemy, b_has, b_choice, b_hash) = b;
    a_loss
        .cmp(&b_loss)
        .then_with(|| a_enemy.cmp(&b_enemy))
        .then_with(|| compare_sidecar(a_has, b_has, a_choice, b_choice))
        .then_with(|| cmp_retention_hash(a_hash, b_hash))
}

#[inline]
fn tie_break_deterministic<S: PruneSource>(source: &S, a: NodeId, b: NodeId) -> RankOrder {
    cmp_ties(source.tie_break_fields(a), source.tie_break_fields(b)).then_with(|| a.cmp(&b))
}

// HotBeamRetention.ComputeNicheQuotas.
fn compute_niche_quotas(
    rem: usize,
    is_turn_boundary: bool,
) -> (usize, usize, usize, usize, usize, usize) {
    match rem {
        0 => (0, 0, 0, 0, 0, 0),
        1 => (1, 0, 0, 0, 0, 0),
        2 => (1, 1, 0, 0, 0, 0),
        3 => (1, 1, 0, 1, 0, 0),
        4 => (1, 1, 1, 1, 0, 0),
        5 => (1, 1, 1, 1, 0, 1),
        _ if is_turn_boundary => {
            let survival = (rem * 16 / 100).max(1);
            let tempo = (rem * 13 / 100).max(1);
            let setup = (rem * 16 / 100).max(1);
            let niche5 = (rem * 12 / 100).max(1);
            let optionality = if niche5 >= 2 {
                ((niche5 * 35 + 50) / 100).max(1)
            } else {
                0
            };
            let primary = (rem - survival - tempo - setup - niche5).max(1);
            (
                primary,
                survival,
                tempo,
                setup,
                optionality,
                niche5 - optionality,
            )
        }
        _ => {
            let survival = (rem * 14 / 100).max(1);
            let tempo = (rem * 11 / 100).max(1);
            let setup = (rem * 14 / 100).max(1);
            let optionality = (rem * 10).div_ceil(100).max(rem * 12 / 100);
            let pareto = if rem >= 10 { (rem * 7 / 100).max(1) } else { 0 };
            let primary = (rem - survival - tempo - setup - optionality - pareto).max(1);
            (primary, survival, tempo, setup, optionality, pareto)
        }
    }
}

#[inline]
fn cmp_primary_desc<S: PruneSource>(
    source: &S,
    a: NodeId,
    b: NodeId,
    root: &RootEvalBaseline,
    use_rollout_scores: bool,
) -> std::cmp::Ordering {
    source
        .outcome_rank(b, root, use_rollout_scores)
        .cmp(&source.outcome_rank(a, root, use_rollout_scores))
        .then_with(|| {
            let sa = node_beam_score(source, a, use_rollout_scores);
            let sb = node_beam_score(source, b, use_rollout_scores);
            sb.total_cmp(&sa)
        })
        .then_with(|| tie_break_deterministic(source, a, b))
}

fn allocate_potion_bucket_quotas(
    counts: [usize; 4],
    total_quota: usize,
    prefer_potion_buckets: bool,
    relaxed_potion_turn: Option<i32>,
    has_forced_potions: bool,
) -> [usize; 4] {
    let mut quotas = [0usize; 4];
    let active_buckets = counts.iter().filter(|&&c| c > 0).count();
    if active_buckets == 0 || total_quota == 0 {
        return quotas;
    }
    if active_buckets == 1 {
        for b in 0..4 {
            if counts[b] > 0 {
                quotas[b] = counts[b].min(total_quota);
                return quotas;
            }
        }
    }

    let mut remaining = total_quota;
    if counts[0] > 0 {
        let zero_target = if let (true, Some(turn)) = (prefer_potion_buckets, relaxed_potion_turn) {
            if has_forced_potions {
                // Match C# survival's forced-potion reserve, including rounding down.
                let zero_pct = if turn <= 1 { 40 } else { 25 };
                ((total_quota * zero_pct) / 100).max(1)
            } else {
                (total_quota * 25)
                    .div_ceil(100)
                    .clamp(1, total_quota.saturating_sub(1).max(1))
            }
        } else {
            let zero_pct = if prefer_potion_buckets { 35 } else { 60 };
            ((total_quota * zero_pct) / 100).max(1)
        };
        let take0 = counts[0].min(zero_target);
        quotas[0] = take0;
        remaining -= take0;
    }

    let mut other_buckets = counts[1..4].iter().filter(|&&c| c > 0).count();
    if other_buckets > 0 && remaining > 0 {
        if prefer_potion_buckets && counts[1] > 0 && other_buckets > 1 {
            let one_pct = if relaxed_potion_turn.is_some_and(|turn| turn <= 1) && counts[2] > 0 {
                45
            } else {
                55
            };
            let one_target = ((remaining * one_pct) / 100).max(1);
            let take1 = counts[1].min(one_target);
            quotas[1] = take1;
            remaining -= take1;
            other_buckets -= 1;
        }
        if other_buckets > 0 && remaining > 0 {
            let share = (remaining / other_buckets).max(1);
            for b in 1..4 {
                if counts[b] == 0 || quotas[b] > 0 || remaining == 0 {
                    continue;
                }
                let take = counts[b].min(share.min(remaining));
                quotas[b] = take;
                remaining -= take;
            }
        }
    }

    let start = if prefer_potion_buckets { 1 } else { 0 };
    while remaining > 0 {
        let mut progressed = false;
        for step in 0..4 {
            if remaining == 0 {
                break;
            }
            let b = (start + step) % 4;
            if quotas[b] < counts[b] {
                quotas[b] += 1;
                remaining -= 1;
                progressed = true;
            }
        }
        if !progressed {
            break;
        }
    }
    quotas
}

fn backfill_continuations<'a, T: Copy + Eq + Hash>(
    selected: &mut Vec<T>,
    ranked: impl Iterator<Item = T> + Clone,
    key: impl Fn(T) -> PackedContinuation<'a>,
) {
    let quota = selected.len();
    let mut seen_keys = HashSet::with_capacity(quota);
    let mut insert_key = |id| {
        let continuation = key(id);
        continuation.bytes.is_empty() || seen_keys.insert(continuation)
    };
    selected.retain(|&id| insert_key(id));
    if selected.len() == quota {
        return;
    }
    let mut seen_ids: HashSet<_> = selected.iter().copied().collect();
    for id in ranked.clone() {
        if selected.len() == quota {
            return;
        }
        if !seen_ids.contains(&id) && insert_key(id) {
            seen_ids.insert(id);
            selected.push(id);
        }
    }
    for id in ranked {
        if selected.len() == quota {
            break;
        }
        if seen_ids.insert(id) {
            selected.push(id);
        }
    }
}

#[derive(Clone, Copy)]
enum RetentionLane {
    Rollout,
    Choice,
    Strategy,
    Survival,
    Tempo,
    Investment,
    Optionality,
}

#[derive(Clone, Copy)]
struct RetentionPolicy {
    turn_boundary: bool,
    preserve_theft: bool,
    growth: bool,
    relic: bool,
    forced: bool,
    require_explicit: bool,
}

impl RetentionPolicy {
    fn compare(self, lane: RetentionLane, a: &PruneKey, b: &PruneKey) -> RankOrder {
        let theft = || {
            if self.preserve_theft {
                a.theft_cmp(b)
            } else {
                RankOrder::Equal
            }
        };
        let primary = || b.primary.total_cmp(&a.primary).then_with(|| a.tie_cmp(b));
        match lane {
            RetentionLane::Rollout => b
                .rank
                .cmp(&a.rank)
                .then_with(|| compare_sidecar(a.has_rollout, b.has_rollout, a.aux, b.aux))
                .then_with(theft)
                .then_with(primary),
            RetentionLane::Choice => compare_sidecar(a.has_choice, b.has_choice, a.aux, b.aux)
                .then_with(theft)
                .then_with(primary),
            _ => a
                .death_saves
                .cmp(&b.death_saves)
                .then_with(|| b.rank.cmp(&a.rank))
                .then_with(theft)
                .then_with(|| match lane {
                    RetentionLane::Strategy => {
                        let credit = |k: &PruneKey| k.growth_credit + k.relic.hp_credit;
                        let count = |k: &PruneKey| k.growth_count + k.relic.satisfied_priority;
                        credit(b)
                            .cmp(&credit(a))
                            .then_with(|| count(b).cmp(&count(a)))
                            .then_with(|| a.relic.distance.cmp(&b.relic.distance))
                            .then_with(|| a.loss_centi.cmp(&b.loss_centi))
                    }
                    RetentionLane::Survival => {
                        let loss = |k: &PruneKey| {
                            let credit = if self.growth || self.relic {
                                k.growth_credit + k.relic.total_hp_credit()
                            } else {
                                0
                            };
                            k.loss_centi - credit * weights::HP_FIXED_SCALE
                        };
                        let defense = |k: &PruneKey| i32::from(k.player_hp) + i32::from(k.defense);
                        loss(a)
                            .cmp(&loss(b))
                            .then_with(|| defense(b).cmp(&defense(a)))
                            .then_with(|| b.player_hp.cmp(&a.player_hp))
                            .then_with(|| a.enemy_hp.cmp(&b.enemy_hp))
                    }
                    RetentionLane::Tempo => a
                        .enemies
                        .cmp(&b.enemies)
                        .then_with(|| a.enemy_hp.cmp(&b.enemy_hp))
                        .then_with(|| a.loss_centi.cmp(&b.loss_centi)),
                    RetentionLane::Investment => b
                        .investment()
                        .cmp(&a.investment())
                        .then_with(|| a.loss_centi.cmp(&b.loss_centi))
                        .then_with(|| b.setup.cmp(&a.setup)),
                    RetentionLane::Optionality => {
                        let combo = || {
                            if self.turn_boundary {
                                RankOrder::Equal
                            } else {
                                b.combo().cmp(&a.combo())
                            }
                        };
                        combo()
                            .then_with(|| b.optionality.cmp(&a.optionality))
                            .then_with(|| b.investment().cmp(&a.investment()))
                            .then_with(|| a.loss_centi.cmp(&b.loss_centi))
                    }
                    _ => unreachable!(),
                })
                .then_with(primary),
        }
    }

    fn dominates(self, a: &PruneKey, b: &PruneKey) -> bool {
        if a.rank < b.rank
            || a.death_saves > b.death_saves
            || a.loss_centi > b.loss_centi
            || a.player_hp < b.player_hp
            || a.defense < b.defense
            || a.enemy_hp > b.enemy_hp
            || a.enemies > b.enemies
            || a.setup < b.setup
            || a.board < b.board
            || a.dark < b.dark
            || a.poison_doom < b.poison_doom
            || a.optionality < b.optionality
            || a.playable < b.playable
            || a.optional_paid > b.optional_paid
            || a.potion_cost > b.potion_cost
            || a.primary < b.primary
        {
            return false;
        }
        let mut strictly_better = false;
        if self.preserve_theft {
            let a_stolen = if a.theft_lost {
                a.outstanding_stolen
            } else {
                0
            };
            let b_stolen = if b.theft_lost {
                b.outstanding_stolen
            } else {
                0
            };
            if a.theft_lost > b.theft_lost
                || a.forfeits_gold > b.forfeits_gold
                || a_stolen > b_stolen
                || a.outstanding_stolen > b.outstanding_stolen
            {
                return false;
            }
            strictly_better |= a.theft_lost < b.theft_lost
                || a.forfeits_gold < b.forfeits_gold
                || a_stolen < b_stolen;
        }
        if self.forced {
            if (a.forced_match_mask & b.forced_match_mask) != b.forced_match_mask {
                return false;
            }
            strictly_better |= a.forced_match_mask != b.forced_match_mask;
        }
        if self.require_explicit {
            if b.explicit_potions > 0 && a.explicit_potions == 0 {
                return false;
            }
            strictly_better |= a.explicit_potions > 0 && b.explicit_potions == 0;
        }
        if self.growth {
            if a.growth_credit < b.growth_credit || a.growth_count < b.growth_count {
                return false;
            }
            strictly_better |= a.growth_credit > b.growth_credit || a.growth_count > b.growth_count;
        }
        if self.relic {
            if (a.relic.satisfied_mask & b.relic.satisfied_mask) != b.relic.satisfied_mask
                || a.relic.total_hp_credit() < b.relic.total_hp_credit()
                || a.relic.satisfied_priority < b.relic.satisfied_priority
                || a.relic.distance > b.relic.distance
            {
                return false;
            }
            strictly_better |= a.relic.satisfied_mask != b.relic.satisfied_mask
                || a.relic.total_hp_credit() > b.relic.total_hp_credit()
                || a.relic.satisfied_priority > b.relic.satisfied_priority
                || a.relic.distance < b.relic.distance;
        }
        strictly_better
            || a.death_saves < b.death_saves
            || a.loss_centi < b.loss_centi
            || a.player_hp > b.player_hp
            || a.defense > b.defense
            || a.enemy_hp < b.enemy_hp
            || a.enemies < b.enemies
            || a.setup > b.setup
            || a.board > b.board
            || a.dark > b.dark
            || a.poison_doom > b.poison_doom
            || a.optionality > b.optionality
            || a.playable > b.playable
            || a.optional_paid < b.optional_paid
            || a.potion_cost < b.potion_cost
            || a.primary > b.primary
    }
}

impl BucketPruneScratch {
    fn select(&mut self, i: usize) {
        self.marks[i] = 1;
        self.selected.push(i);
        self.groups[self.group_for[i]].selected += 1;
    }

    fn available(&self, i: usize, cap: u8) -> bool {
        self.groups[self.group_for[i]].selected < cap
    }

    // HotBeamRetention.SelectTopKUnmarked. A niche and its Pareto runners-up share
    // the remaining seats for each signature. A partial sort is enough after filtering.
    fn select_lane(
        &mut self,
        seats: usize,
        extras: usize,
        cap: u8,
        cmp: impl Fn(&PruneKey, &PruneKey) -> RankOrder,
    ) -> SmallVec<[usize; PER_NICHE_PARETO_TOP_K]> {
        let limit = seats + extras;
        if limit == 0 {
            return SmallVec::new();
        }
        for group in &mut self.groups {
            group.lane_len = 0;
        }
        for (i, &mark) in self.marks.iter().enumerate() {
            if mark != 0 {
                continue;
            }
            let group = &mut self.groups[self.group_for[i]];
            let room = cap - group.selected;
            if room == 0 {
                continue;
            }
            let len = usize::from(group.lane_len);
            if group.lane_len < room {
                group.lane_best[len] = i;
                group.lane_len += 1;
            } else {
                let group_best = &mut group.lane_best[..len];
                let worst = group_best
                    .iter_mut()
                    .max_by(|a, b| cmp(&self.keys[**a], &self.keys[**b]))
                    .unwrap();
                if cmp(&self.keys[i], &self.keys[*worst]).is_lt() {
                    *worst = i;
                }
            }
        }
        self.lane_order.clear();
        self.lane_order.extend(
            self.groups
                .iter()
                .flat_map(|g| g.lane_best[..usize::from(g.lane_len)].iter().copied()),
        );
        let compare = |&a: &usize, &b: &usize| cmp(&self.keys[a], &self.keys[b]);
        if self.lane_order.len() > limit {
            self.lane_order.select_nth_unstable_by(limit, compare);
            self.lane_order.truncate(limit);
        }
        self.lane_order.sort_unstable_by(compare);
        let picked = seats.min(self.lane_order.len());
        for pos in 0..picked {
            self.select(self.lane_order[pos]);
        }
        self.lane_order[picked..].iter().copied().collect()
    }
}

#[allow(clippy::too_many_arguments)]
fn select_from_potion_bucket_scratch<S: PruneSource>(
    source: &S,
    bucket: &mut BucketPruneScratch,
    quota: usize,
    bucket_index: usize,
    root: &RootEvalBaseline,
    second_rank_band: bool,
    _aggressive_power_commitment: bool,
    prefer_potion_buckets: bool,
    is_turn_boundary: bool,
    use_rollout_scores: bool,
    continuation_key: Option<&ContinuationKey<'_>>,
    pool: Option<&rayon::ThreadPool>,
) {
    use rayon::prelude::*;
    bucket.out.clear();
    let count = bucket.nodes.len();
    if count <= quota {
        bucket.out.extend(
            bucket
                .nodes
                .iter()
                .map(|&id| (source.beam_score(id, use_rollout_scores), id)),
        );
        return;
    }

    bucket.keys.clear();
    let key_for = |&id: &NodeId| source.build_prune_entry(id, root, use_rollout_scores);
    if let Some(pool) = pool.filter(|_| count >= 1024) {
        pool.install(|| {
            bucket
                .nodes
                .par_iter()
                .map(key_for)
                .collect_into_vec(&mut bucket.keys)
        });
    } else {
        bucket.keys.extend(bucket.nodes.iter().map(key_for));
    }
    bucket.order.clear();
    bucket.order.extend(0..count);
    bucket
        .order
        .sort_unstable_by(|&a, &b| bucket.keys[a].primary_cmp(&bucket.keys[b]));
    bucket.marks.clear();
    bucket.marks.resize(count, 0);
    bucket.selected.clear();
    bucket.signature_groups.clear();
    bucket.group_for.clear();
    bucket.groups.clear();
    for key in &bucket.keys {
        let group = *bucket
            .signature_groups
            .entry(key.signature)
            .or_insert_with(|| {
                bucket.groups.push(SignatureGroup::default());
                bucket.groups.len() - 1
            });
        bucket.group_for.push(group);
    }

    let cap = if is_turn_boundary { 2 } else { 3 };
    let policy = RetentionPolicy {
        turn_boundary: is_turn_boundary,
        preserve_theft: root.theft_policy == SolverTheftPolicy::PreserveResources,
        growth: !root.ignore_long_term_rewards && root.effective_has_growth_targets,
        relic: !root.active_relic_targets.is_empty(),
        forced: root.all_forced_potion_mask != 0,
        require_explicit: root.initial_player_max_hp > 0
            && root.effective_potion_policy == SolverPotionPolicy::RequireAtLeastOne,
    };

    // HotBeamRetention.SelectFromBucket reserves a bounded number of potion representatives.
    if bucket_index >= 1 && quota >= 6 {
        let percent = if prefer_potion_buckets { 25 } else { 15 };
        let limit = (quota * percent / 100).min(quota - 5).clamp(1, 16);
        let mut seen = SmallVec::<[(u16, i16); 16]>::new();
        let potion_signature = |k: &PruneKey| (k.potion_mask, k.potion_cost);
        for pos in 0..count {
            if bucket.selected.len() == limit {
                break;
            }
            let i = bucket.order[pos];
            let sig = potion_signature(&bucket.keys[i]);
            if !seen.contains(&sig) && bucket.available(i, cap) {
                seen.push(sig);
                bucket.select(i);
            }
        }
        if quota >= 16 && seen.len() > 1 {
            for sig in seen {
                if bucket.selected.len() == limit {
                    break;
                }
                if let Some(i) = bucket.order.iter().copied().find(|&i| {
                    bucket.marks[i] == 0
                        && potion_signature(&bucket.keys[i]) == sig
                        && bucket.available(i, cap)
                }) {
                    bucket.select(i);
                }
            }
        }
    }
    let remaining = quota - bucket.selected.len();
    let (mut primary, mut survival, mut tempo, mut investment, mut optionality, mut pareto) =
        compute_niche_quotas(remaining, is_turn_boundary);
    let has_strategy = policy.growth || policy.relic;
    let mut strategy = 0;
    if has_strategy && remaining >= 3 {
        let desired = if remaining < 6 {
            1
        } else {
            (remaining / 10).clamp(2, 12)
        };
        let avail_primary = primary.saturating_sub(1);
        let pool = avail_primary + optionality;
        if desired <= pool {
            let mut from_opt = ((desired * optionality + pool / 2) / pool).min(optionality);
            let from_primary = (desired - from_opt).min(avail_primary);
            from_opt = (desired - from_primary).min(optionality).max(from_opt);
            primary -= from_primary;
            optionality -= from_opt;
            strategy = from_primary + from_opt;
        } else {
            primary -= avail_primary;
            optionality = 0;
            strategy = pool;
            for seats in [&mut pareto, &mut tempo, &mut investment] {
                let take = (desired - strategy).min(*seats);
                *seats -= take;
                strategy += take;
            }
            let take = (desired - strategy).min(survival.saturating_sub(1));
            survival -= take;
            strategy += take;
        }
    }
    let rollout = use_rollout_scores && bucket.keys.iter().any(|k| k.has_rollout);
    let choice = !is_turn_boundary && !rollout && bucket.keys.iter().any(|k| k.has_choice);
    let min_blended = primary.min(((remaining - strategy).max(1) * 34).div_ceil(100).max(1));
    let mut max_sidecar = primary - min_blended;
    let floor = if primary >= 6 {
        2
    } else {
        usize::from(primary >= 3)
    };
    if (rollout || choice) && primary >= 6 && max_sidecar < 2 {
        max_sidecar = (primary - 1).min(2);
    }
    let sidecar = if (rollout || choice) && primary >= 3 {
        (primary * if rollout { 20 } else { 18 } / 100)
            .max(floor)
            .min(max_sidecar)
    } else {
        0
    };
    let blended = primary - sidecar;
    let extra = if pareto > 0 {
        PER_NICHE_PARETO_TOP_K
    } else {
        0
    };
    let mut runners: [SmallVec<[usize; PER_NICHE_PARETO_TOP_K]>; NICHE_SLOT_COUNT] =
        Default::default();

    // An explicitly requested secondary rank band still starts below the leading primary band.
    let mut primary_order = Vec::new();
    if second_rank_band && blended > 0 {
        primary_order.extend(
            bucket
                .order
                .iter()
                .copied()
                .filter(|&i| bucket.marks[i] == 0),
        );
        BeamWidthPortfolio::move_leading_band_to_tail(&mut primary_order, blended);
    }
    let mut added = 0;
    for pos in 0..if primary_order.is_empty() {
        count
    } else {
        primary_order.len()
    } {
        let i = if primary_order.is_empty() {
            bucket.order[pos]
        } else {
            primary_order[pos]
        };
        if bucket.marks[i] != 0 || !bucket.available(i, cap) {
            continue;
        }
        if added < blended {
            bucket.select(i);
            added += 1;
        } else if runners[0].len() < extra {
            let group = bucket.group_for[i];
            let queued = runners[0]
                .iter()
                .filter(|&&j| bucket.group_for[j] == group)
                .count();
            if usize::from(bucket.groups[group].selected) + queued < usize::from(cap) {
                runners[0].push(i);
            }
        } else {
            break;
        }
    }
    let lanes = [
        (
            5,
            sidecar,
            rollout || choice,
            if rollout {
                RetentionLane::Rollout
            } else {
                RetentionLane::Choice
            },
        ),
        (6, strategy, has_strategy, RetentionLane::Strategy),
        (1, survival, true, RetentionLane::Survival),
        (2, tempo, true, RetentionLane::Tempo),
        (3, investment, true, RetentionLane::Investment),
        (4, optionality, true, RetentionLane::Optionality),
    ];
    for (slot, seats, enabled, lane) in lanes {
        if enabled && bucket.selected.len() < quota {
            runners[slot] = bucket.select_lane(
                seats.min(quota - bucket.selected.len()),
                extra,
                cap,
                |a, b| policy.compare(lane, a, b),
            );
        }
    }

    // HotBeamRetention.IsDominatedInFullPoolPareto. Only selectable competitors
    // can dominate a runner-up, while all already selected candidates can dominate it.
    if pareto != 0 && bucket.selected.len() < quota {
        let mut pareto_pool = SmallVec::<[usize; 256]>::new();
        for rank in 0..PER_NICHE_PARETO_TOP_K {
            for lane in [6, 3, 1, 2, 4, 5, 0] {
                if let Some(&i) = runners[lane].get(rank) {
                    if bucket.marks[i] == 0 && bucket.available(i, cap) {
                        bucket.marks[i] = 2;
                        pareto_pool.push(i);
                    }
                }
            }
        }
        let budget = pareto.min(quota - bucket.selected.len());
        let mut picked = 0;
        for &i in &pareto_pool {
            if picked == budget {
                break;
            }
            if !bucket.available(i, cap) {
                continue;
            }
            let key = &bucket.keys[i];
            if bucket
                .selected
                .iter()
                .any(|&j| policy.dominates(&bucket.keys[j], key))
                || pareto_pool.iter().any(|&j| {
                    j != i
                        && bucket.marks[j] != 1
                        && bucket.available(j, cap)
                        && policy.dominates(&bucket.keys[j], key)
                })
            {
                continue;
            }
            bucket.select(i);
            picked += 1;
        }
    }

    // HotBeamRetention primary spillover, then narrow-tree backfill.
    for pos in 0..count {
        if bucket.selected.len() == quota {
            break;
        }
        let i = bucket.order[pos];
        if bucket.marks[i] != 1 && bucket.available(i, cap) {
            bucket.select(i);
        }
    }
    for &i in &bucket.order {
        if bucket.selected.len() == quota {
            break;
        }
        if bucket.marks[i] != 1 {
            bucket.selected.push(i);
        }
    }
    if let Some(key) = continuation_key {
        backfill_continuations(&mut bucket.selected, bucket.order.iter().copied(), |i| {
            key(bucket.keys[i].node_id)
        });
    }
    bucket.out.extend(bucket.selected.iter().map(|&i| {
        let k = &bucket.keys[i];
        (k.primary, k.node_id)
    }));
}

#[cfg(test)]
mod tests {
    use super::*;
    #[allow(unused_imports)]
    use crate::arena::{PackedHandle, SearchNode};
    use crate::eval::{StoredFastEval, StoredNodeEval};
    use crate::hash::StateHash;

    #[test]
    fn continuation_backfill_trades_duplicates_for_distinct_states_first() {
        let packed: [&[u8]; 5] = [
            b"draw1/rng0", b"draw1/rng0", b"draw2/rng0", b"draw1/rng1", b"draw2/rng0",
        ];
        let key = |id: NodeId| PackedContinuation {
            hash: StateHash(1), // A hash collision must still compare the packed state.
            bytes: packed[id.0 as usize],
            used_potion_slots: 1,
            forced_uses: 0,
        };
        let mut selected = vec![NodeId(1), NodeId(0), NodeId(4)];
        let primary = (0..5).map(NodeId);
        backfill_continuations(&mut selected, primary.clone(), &key);
        assert_eq!(selected, [NodeId(1), NodeId(4), NodeId(3)]);

        let mut selected: Vec<_> = primary.clone().collect();
        backfill_continuations(&mut selected, primary, &key);
        assert_eq!(
            selected,
            [NodeId(0), NodeId(2), NodeId(3), NodeId(1), NodeId(4)]
        );

        let key = |id: NodeId| PackedContinuation {
            used_potion_slots: u16::from(id == NodeId(1)),
            forced_uses: u64::from(id == NodeId(2)),
            bytes: packed[0],
            ..key(id)
        };
        let mut selected = vec![NodeId(0), NodeId(1), NodeId(2)];
        backfill_continuations(&mut selected, (0..5).map(NodeId), key);
        assert_eq!(selected, [NodeId(0), NodeId(1), NodeId(2)]);
    }

    fn make_tied_node(
        arena: &mut NodeArena,
        hash_lo: u64,
        has_choice_lookahead: bool,
        rollout_score: Option<f64>,
    ) -> NodeId {
        let mut full = StoredNodeEval::default();
        full.beam_rank_score = 1234.0;
        full.has_choice_lookahead = has_choice_lookahead;
        full.choice_lookahead_score = if has_choice_lookahead {
            rollout_score
        } else {
            None
        };
        full.rollout_score = None;

        let mut fast = StoredFastEval::default();
        fast.cumulative_hp_lost = 5;
        fast.enemy_hp = 100;
        fast.alive_enemy_count = 1;

        let mut node = SearchNode {
            state_hash: StateHash::from_parts(0, hash_lo),
            beam_rank_score: 1234.0,
            turn: 1,
            action_count: 1,
            fast_eval: fast,
            ..Default::default()
        };
        node.set_full_eval(&full);
        arena.push_node(node)
    }

    #[test]
    fn retention_backfills_continuations_inside_each_width_limit() {
        let mut arena = NodeArena::default();
        let candidates: Vec<_> = (0..3)
            .map(|_| make_tied_node(&mut arena, 1, false, None))
            .collect();
        let key = |id: NodeId| PackedContinuation {
            hash: arena.get(id).state_hash,
            bytes: if id == candidates[2] { b"distinct" } else { b"same" },
            used_potion_slots: 0,
            forced_uses: 0,
        };
        let root = RootEvalBaseline::default();
        let mut selected = Vec::new();
        let mut scratch = PruneScratch::default();
        let options = RetentionOptions { continuation_key: Some(&key), ..Default::default() };
        for (width, explicit, boundary, expected) in [
            (2, None, false, &[candidates[0], candidates[2]][..]),
            (2, None, true, &[candidates[0], candidates[2]][..]),
            (2, Some(2), false, &[candidates[0], candidates[2]][..]),
            (3, None, false, &candidates[..]),
        ] {
            BeamRetentionPolicy::prune_with_source_into(
                &arena, &candidates, width, explicit, None, &root,
                false, false, false, boundary, false, options, None,
                &mut selected, &mut scratch,
            );
            assert_eq!(selected, expected);
        }
    }

    #[test]
    fn w640_paid_rescue_matches_csharp_with_forced_potions() {
        const BUCKET_SIZE: u32 = 400;
        let keys: Vec<_> = (0..3 * BUCKET_SIZE)
            .map(|id| {
                let offset = id % BUCKET_SIZE;
                (if offset == 1 { id - 1 } else { id }).to_le_bytes()
            })
            .collect();

        for forced in [false, true] {
            let root = RootEvalBaseline {
                initial_player_max_hp: 80,
                initial_player_hp: 70,
                all_forced_potion_mask: u64::from(forced),
                forced_directive_count: usize::from(forced),
                ..Default::default()
            };
            let mut arena = NodeArena::default();
            let mut candidates = Vec::new();
            for (id, key) in keys.iter().enumerate() {
                let bucket = (id as u32 / BUCKET_SIZE) as u8;
                let forced_used = forced && bucket > 0;
                let score = (5000 - id) as f64;
                let mut node = SearchNode {
                    state_hash: StateHash(u128::from(u32::from_le_bytes(*key))),
                    beam_rank_score: score,
                    turn: 1,
                    potion_count: bucket,
                    explicit_potion_count: bucket,
                    optional_paid_potion_count: bucket - u8::from(forced_used),
                    used_potion_slot_mask: [0, 1, 3][bucket as usize],
                    forced_used_mask: u64::from(forced_used),
                    ..Default::default()
                };
                node.fast_eval.player_hp = 70;
                node.fast_eval.player_max_hp = 80;
                node.fast_eval.enemy_hp = 100;
                node.fast_eval.alive_enemy_count = 1;
                node.set_full_eval(&StoredNodeEval {
                    beam_rank_score: score,
                    ..Default::default()
                });
                candidates.push(arena.push_node(node));
            }
            let key = |id: NodeId| {
                let node = arena.get(id);
                PackedContinuation {
                    hash: node.state_hash,
                    bytes: &keys[id.0 as usize],
                    used_potion_slots: node.used_potion_slot_mask,
                    forced_uses: node.forced_used_mask,
                }
            };

            // The ordered results were captured from HotBeamRetention on this common pool.
            let cases = if forced {
                [(0, [256, 172, 212]), (1, [256, 172, 212]), (2, [160, 264, 216])]
            } else {
                [(0, [160, 216, 264]), (1, [160, 216, 264]), (2, [160, 264, 216])]
            };
            for (turn_layer, quotas) in cases {
                for structured in [false, true] {
                    let mut selected = Vec::new();
                    BeamRetentionPolicy::prune_with_source_into(
                        &arena, &candidates, 640, None, None, &root, false, false, true,
                        false, false,
                        RetentionOptions {
                            continuation_key: structured.then_some(&key),
                            relaxed_potion_turn: Some(turn_layer),
                        },
                        None, &mut selected, &mut PruneScratch::default(),
                    );

                    let actual_quotas = [0, 1, 2].map(|bucket| {
                        selected.iter().filter(|id| id.0 / BUCKET_SIZE == bucket).count() as u32
                    });
                    assert_eq!(actual_quotas, quotas, "forced={forced} turn={turn_layer} structured={structured}");
                    let expected: Vec<_> = quotas.into_iter().enumerate().flat_map(|(bucket, quota)| {
                        let start = bucket as u32 * BUCKET_SIZE;
                        (start..start + quota + u32::from(structured))
                            .filter(move |&id| !structured || id != start + 1)
                            .map(NodeId)
                    }).collect();
                    assert_eq!(selected, expected, "forced={forced} turn={turn_layer} structured={structured}");
                }
            }
        }
    }

    #[test]
    fn rollout_retention_matches_csharp_on_the_same_pool() {
        #[derive(serde::Deserialize)]
        #[serde(rename_all = "camelCase")]
        struct Group {
            count: usize,
            score: f64,
            enemy_hp: i32,
            hp_lost: i16,
            rollout_death_saves: u8,
        }

        #[derive(serde::Deserialize)]
        #[serde(rename_all = "camelCase")]
        struct Case {
            beam_width: usize,
            use_rollout_scores: bool,
            csharp_selected: Vec<u32>,
        }

        #[derive(serde::Deserialize)]
        struct Fixture {
            groups: Vec<Group>,
            cases: Vec<Case>,
        }

        // Both the candidate groups and the ordered results come from HotBeamRetention.PruneLayer.
        let fixture: Fixture =
            serde_json::from_str(include_str!("fixtures/rollout-retention-csharp.json")).unwrap();
        let root = RootEvalBaseline::default();
        let mut arena = NodeArena::default();
        let mut candidates = Vec::new();
        for group in fixture.groups {
            for _ in 0..group.count {
                let mut node = SearchNode {
                    state_hash: StateHash(candidates.len() as u128),
                    ..Default::default()
                };
                node.fast_eval.enemy_hp = group.enemy_hp;
                node.fast_eval.cumulative_hp_lost = group.hp_lost;
                node.set_full_eval(&StoredNodeEval {
                    beam_rank_score: group.score,
                    ..Default::default()
                });
                let rank = crate::eval::outcome_rank(
                    false,
                    false,
                    false,
                    group.rollout_death_saves,
                    false,
                );
                node.set_ranked_rollout(group.score, rank);
                candidates.push(arena.push_node(node));
            }
        }

        for case in fixture.cases {
            let selected = BeamRetentionPolicy::prune_wave_with_rollout(
                &mut arena,
                &candidates,
                case.beam_width,
                None,
                None,
                &root,
                false,
                false,
                false,
                case.use_rollout_scores,
            );
            let ids: Vec<_> = selected.into_iter().map(|id| id.0).collect();
            assert_eq!(
                ids, case.csharp_selected,
                "beam width {}, rollout scores {}",
                case.beam_width, case.use_rollout_scores
            );
        }
    }

    #[test]
    fn tie_break_choice_lookahead_mixed_is_strict_total_order() {
        let root = RootEvalBaseline::default();
        let mut arena = NodeArena::default();
        let mut ids = Vec::with_capacity(32);

        // Exact 3-node cycle witness that panicked without the ha vs hb guard
        ids.push(make_tied_node(&mut arena, 100, true, Some(200.0)));
        ids.push(make_tied_node(&mut arena, 50, false, None));
        ids.push(make_tied_node(&mut arena, 10, true, Some(100.0)));

        // Mix of has_choice_lookahead true/false with reversed/shuffled hashes and scores
        for i in 0..29u64 {
            let has_la = (i % 2) == 0;
            let hash_lo = ((29 - i) * 17) ^ 0x55;
            let rollout = if has_la {
                Some(((i * 37) % 13) as f64 * 10.0)
            } else {
                Some(999.0)
            };
            ids.push(make_tied_node(&mut arena, hash_lo, has_la, rollout));
        }

        for &a in &ids {
            assert_eq!(
                cmp_primary_desc(&arena, a, a, &root, false),
                std::cmp::Ordering::Equal
            );
            for &b in &ids {
                let ab = cmp_primary_desc(&arena, a, b, &root, false);
                let ba = cmp_primary_desc(&arena, b, a, &root, false);
                assert_eq!(ab, ba.reverse(), "antisymmetry violated for {a:?} vs {b:?}");
                if !ab.is_gt() {
                    for &c in &ids {
                        let bc = cmp_primary_desc(&arena, b, c, &root, false);
                        if !bc.is_gt() {
                            let ac = cmp_primary_desc(&arena, a, c, &root, false);
                            assert!(
                                !ac.is_gt(),
                                "transitivity violated for {a:?} <= {b:?} <= {c:?}"
                            );
                        }
                    }
                }
            }
        }

        let root = RootEvalBaseline::default();
        let kept = BeamRetentionPolicy::prune_wave_full(
            &mut arena, &ids, 16, None, None, &root, false, false, false, false, false,
        );
        assert_eq!(kept.len(), 16);
    }

    #[test]
    fn pareto_protects_forced_directives_and_recoverable_theft() {
        let mut arena = NodeArena::default();
        let root = RootEvalBaseline {
            all_forced_potion_mask: 3,
            theft_policy: SolverTheftPolicy::PreserveResources,
            ..Default::default()
        };
        let mut better = SearchNode {
            beam_rank_score: 200.0,
            forced_used_mask: 2,
            ..Default::default()
        };
        better.fast_eval.outstanding_stolen = 10;
        let a = arena.push_node(better);
        let b = arena.push_node(SearchNode {
            beam_rank_score: 100.0,
            forced_used_mask: 1,
            ..Default::default()
        });
        let policy = RetentionPolicy {
            turn_boundary: false,
            preserve_theft: true,
            growth: false,
            relic: false,
            forced: true,
            require_explicit: false,
        };
        let b = arena.build_prune_entry(b, &root, false);
        let mut a = arena.build_prune_entry(a, &root, false);
        assert!(!policy.dominates(&a, &b));
        a.forced_match_mask = 3;
        assert!(!policy.dominates(&a, &b));
        a.outstanding_stolen = 0;
        assert!(policy.dominates(&a, &b));
    }

    #[test]
    fn potion_signature_representative_keeps_a_lower_scoring_potion_route() {
        let mut arena = NodeArena::default();
        let mut cands = Vec::with_capacity(220);
        for i in 0..220u64 {
            let mut full = StoredNodeEval::default();
            full.beam_rank_score = ((i.wrapping_mul(37)) % 97) as f64 * 13.0;
            full.effective_defense = (i % 19) as i32;
            full.board_investment = ((i * 5) % 17) as i32;
            full.setup_score = ((i * 3) % 23) as i32;
            full.optionality_cards = (i % 7) as i32;
            let mut fast = StoredFastEval::default();
            fast.cumulative_hp_lost = (i % 11) as i16;
            fast.enemy_hp = 100 - (i % 29) as i32;
            fast.alive_enemy_count = 1;
            let mut node = SearchNode {
                state_hash: StateHash::from_parts(0, i.wrapping_mul(17).wrapping_add(3)),
                beam_rank_score: full.beam_rank_score,
                turn: 1,
                action_count: 1,
                potion_count: 1,
                explicit_potion_count: 1,
                used_potion_slot_mask: 1,
                potion_strategic_cost: 9,
                fast_eval: fast,
                ..Default::default()
            };
            node.set_full_eval(&full);
            cands.push(arena.push_node(node));
        }

        let root = RootEvalBaseline {
            ignore_long_term_rewards: true,
            ..Default::default()
        };
        let mut scratch = PruneScratch::default();
        let mut actual_ids = Vec::new();
        BeamRetentionPolicy::prune_wave_full_into(
            &arena,
            &cands,
            32,
            None,
            None,
            &root,
            false,
            false,
            false,
            false,
            false,
            None,
            &mut actual_ids,
            &mut scratch,
        );

        assert_eq!(actual_ids.len(), 32);
        let top = actual_ids[0];
        assert_eq!(arena.get(top).beam_rank_score, 96.0 * 13.0);

        let other_signature = *cands.last().unwrap();
        let last = arena.get_mut(other_signature);
        last.used_potion_slot_mask = 2;
        last.beam_rank_score = -1_000_000.0;
        let mut expected_ids = Vec::new();
        BeamRetentionPolicy::prune_wave_full_into(
            &arena,
            &cands,
            32,
            None,
            None,
            &root,
            false,
            false,
            false,
            false,
            false,
            None,
            &mut expected_ids,
            &mut scratch,
        );
        assert_eq!(actual_ids[0], expected_ids[0]);
        assert!(expected_ids.contains(&other_signature));
    }
}

#[cfg(test)]
#[path = "pruning_tactical_fixture_tests.rs"]
mod tactical_fixture_tests;
