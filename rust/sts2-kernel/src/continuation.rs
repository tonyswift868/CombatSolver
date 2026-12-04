use crate::content_dispatch::HookListener;
use crate::state::{CardHandle, CreatureHandle};
use serde::{Deserialize, Serialize};
use smallvec::SmallVec;
use std::borrow::Cow;
use sts2_types::{CardPilePosition, CombatSide, PileType, PotionId, PowerId};

#[derive(Clone, Copy, Debug, Eq, PartialEq, Serialize, Deserialize)]
pub enum ChoiceTiming {
    Action,
    PlayerTurnEnd,
    EnemyTurn,
    PlayerTurnStart,
}

#[derive(Clone, Debug, Eq, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ChoiceRequest {
    pub timing: ChoiceTiming,
    pub source_id: Cow<'static, str>,
    pub source_pile: PileType,
    pub min_count: usize,
    pub max_count: usize,
    pub candidates: SmallVec<[CardHandle; 16]>,
    pub can_skip: bool,
}

#[derive(Clone, Copy, Debug, Eq, PartialEq)]
pub struct CardPlayResources {
    pub energy_spent: i32,
    pub energy_value: i32,
    pub stars_spent: i32,
    pub star_value: i32,
    pub captured_energy_x: Option<i32>,
    pub captured_star_x: Option<i32>,
}

#[derive(Clone, Copy, Debug, Eq, PartialEq)]
pub enum CardSelectActionKind {
    DiscardSelected,
    ExhaustSelected,
    MoveSelectedToPile {
        pile: PileType,
        position: CardPilePosition,
    },
}

#[derive(Clone, Copy, Debug, Eq, PartialEq)]
pub enum DrawStage {
    Start,
    Drawing,
    AfterShuffle,
}

#[derive(Clone, Debug, Eq, PartialEq)]
pub enum DrawCompletion {
    Ignore,
    DiscardNonzeroCost(Vec<CardHandle>),
    ReturnToCard(Vec<CardHandle>),
}

#[derive(Clone, Debug, Eq, PartialEq)]
pub enum ResumableHook {
    AfterCardPlayed {
        ctx: crate::content_dispatch::CardPlayContext,
        run_late: bool,
    },
    AfterCardPlayedLate(crate::content_dispatch::CardPlayContext),
    AfterCardDiscarded(CardHandle),
    AfterCardExhausted {
        card: CardHandle,
        caused_by_ethereal: bool,
    },
    AfterDeath {
        target: CreatureHandle,
        card_source: Option<CardHandle>,
        was_removal_prevented: bool,
    },
    BeforeSideTurnEndEarly {
        side: CombatSide,
        participants: SmallVec<[CreatureHandle; 8]>,
    },
}

#[derive(Clone, Debug, Eq, PartialEq)]
pub enum ContinuationFrame {
    CardPlayResume {
        card: CardHandle,
        original_owner_creature: CreatureHandle,
        target: Option<CreatureHandle>,
        play_index: i32,
        play_count: i32,
        play_ordinal: i32,
        is_auto_play: bool,
        result_pile: PileType,
        result_position: CardPilePosition,
        resources: CardPlayResources,
        on_play_resume_step: u8,
        resume_cards: Vec<CardHandle>,
    },
    PotionUseResume {
        potion_slot: usize,
        potion_id: PotionId,
        target: Option<CreatureHandle>,
        resume_step: u8,
    },
    BeforeHandDrawResume {
        paused_listener: HookListener,
        remaining_listeners: Vec<HookListener>,
        is_extra_turn: bool,
        side_turn_start_done: bool,
    },
    AfterShuffleResume {
        paused_listener: Option<HookListener>,
        remaining_listeners: Vec<HookListener>,
    },
    AfterCardDrawnResume {
        card: CardHandle,
        from_hand_draw: bool,
        early: bool,
        remaining_listeners: Vec<HookListener>,
    },
    DrawResume {
        remaining_draws: i32,
        from_hand_draw: bool,
        stage: DrawStage,
        completion: DrawCompletion,
    },
    FinishHandDrawResume {
        is_extra_turn: bool,
        side_turn_start_done: bool,
    },
    AfterPlayerTurnStartResume {
        paused_listener: HookListener,
        remaining_listeners: Vec<HookListener>,
        is_extra_turn: bool,
        side_turn_start_done: bool,
    },
    CardSelectResume {
        source_card: CardHandle,
        action_kind: CardSelectActionKind,
    },
    AutoPlayResume {
        remaining_cards: SmallVec<[CardHandle; 8]>,
        fixed_target: Option<CreatureHandle>,
        spend_resources: bool,
        force_exhaust: Option<bool>,
        move_to_play: bool,
    },
    EndTurnResume {
        stage: u8,
    },
    DeathRevivalResume {
        target: CreatureHandle,
        recursion: u32,
    },
    EnemyTurnResume {
        current_enemy: CreatureHandle,
        remaining_enemies: SmallVec<[CreatureHandle; 8]>,
    },
    AfterAutoPrePlayResume {
        remaining_listeners: Vec<HookListener>,
        stage: u8,
    },
    AfterAutoPostPlayResume {
        remaining_listeners: Vec<HookListener>,
    },
    AfterAutoPostPlayPowerResume {
        creature: CreatureHandle,
        power_id: PowerId,
        remaining_iterations: i32,
    },
    DiscardResume {
        remaining_cards: Vec<CardHandle>,
        draw_count: i32,
        departed_hand: bool,
        sly_cards: SmallVec<[CardHandle; 8]>,
    },
    AutoPlayFromTopResume {
        preloaded: SmallVec<[CardHandle; 8]>,
        remaining: usize,
        force_exhaust: bool,
        upgrade_drawn: bool,
    },
    HookResume {
        hook: ResumableHook,
        remaining_listeners: Vec<HookListener>,
    },
    CardPlayFinish {
        card: CardHandle,
        check_empty_hand: bool,
    },
    ExhaustResume {
        remaining_cards: Vec<CardHandle>,
        notify_hand_departure: bool,
    },
    DeathCleanupResume {
        target: CreatureHandle,
        card_source: Option<CardHandle>,
        should_remove: bool,
        defer_cleanup: bool,
        is_primary_enemy: bool,
    },
    DamageDeathsResume {
        remaining: Vec<CreatureHandle>,
        card_source: Option<CardHandle>,
    },
    AttackResume(Box<crate::commands::damage::AttackContinuation>),
}

impl ContinuationFrame {
    pub fn references_card(&self, card: CardHandle) -> bool {
        let listener_matches = |listener: &HookListener| {
            matches!(listener, HookListener::Card(h) | HookListener::Enchantment(h) | HookListener::Affliction(h) if *h == card)
        };
        match self {
            Self::CardPlayResume { card: source, resume_cards, .. } => {
                *source == card || resume_cards.contains(&card)
            }
            Self::BeforeHandDrawResume { paused_listener, remaining_listeners, .. }
            | Self::AfterPlayerTurnStartResume { paused_listener, remaining_listeners, .. } => {
                listener_matches(paused_listener) || remaining_listeners.iter().any(listener_matches)
            }
            Self::AfterShuffleResume { paused_listener, remaining_listeners } => {
                paused_listener.as_ref().is_some_and(listener_matches)
                    || remaining_listeners.iter().any(listener_matches)
            }
            Self::AfterCardDrawnResume { card: drawn, remaining_listeners, .. } => {
                *drawn == card || remaining_listeners.iter().any(listener_matches)
            }
            Self::DrawResume { completion, .. } => match completion {
                DrawCompletion::Ignore => false,
                DrawCompletion::DiscardNonzeroCost(cards) | DrawCompletion::ReturnToCard(cards) => {
                    cards.contains(&card)
                }
            },
            Self::CardSelectResume { source_card, .. } => *source_card == card,
            Self::AutoPlayResume { remaining_cards, .. } => remaining_cards.contains(&card),
            Self::DiscardResume { remaining_cards, sly_cards, .. } => {
                remaining_cards.contains(&card) || sly_cards.contains(&card)
            }
            Self::AutoPlayFromTopResume { preloaded, .. } => preloaded.contains(&card),
            Self::AfterAutoPrePlayResume { remaining_listeners, .. }
            | Self::AfterAutoPostPlayResume { remaining_listeners } => {
                remaining_listeners.iter().any(listener_matches)
            }
            Self::HookResume { hook, remaining_listeners } => {
                let hook_cards_match = match hook {
                    ResumableHook::AfterCardPlayed { ctx, .. } | ResumableHook::AfterCardPlayedLate(ctx) => ctx.card == card,
                    ResumableHook::AfterCardDiscarded(h) | ResumableHook::AfterCardExhausted { card: h, .. } => *h == card,
                    ResumableHook::AfterDeath { card_source, .. } => *card_source == Some(card),
                    ResumableHook::BeforeSideTurnEndEarly { .. } => false,
                };
                hook_cards_match || remaining_listeners.iter().any(listener_matches)
            }
            Self::CardPlayFinish { card: played, .. } => *played == card,
            Self::ExhaustResume { remaining_cards, .. } => remaining_cards.contains(&card),
            Self::DeathCleanupResume { card_source, .. } | Self::DamageDeathsResume { card_source, .. } => {
                *card_source == Some(card)
            }
            Self::AttackResume(attack) => attack.builder.card_source == Some(card),
            Self::PotionUseResume { .. }
            | Self::FinishHandDrawResume { .. }
            | Self::EndTurnResume { .. }
            | Self::DeathRevivalResume { .. }
            | Self::EnemyTurnResume { .. }
            | Self::AfterAutoPostPlayPowerResume { .. } => false,
        }
    }
}

#[derive(Clone, Debug, Eq, PartialEq)]
pub struct PendingContinuation {
    pub request: ChoiceRequest,
    pub frames: SmallVec<[ContinuationFrame; 2]>,
}

const _: () = assert!(std::mem::size_of::<PendingContinuation>() <= 400);

#[derive(Clone, Debug, Eq, PartialEq)]
pub enum StepOutcome {
    Completed,
    NeedsChoice(Box<ChoiceRequest>),
    CombatEnded { won: bool },
}

const _: () = assert!(std::mem::size_of::<StepOutcome>() <= 16);
