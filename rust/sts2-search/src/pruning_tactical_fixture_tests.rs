use super::*;
use crate::arena::SearchNode;
use crate::eval::{StoredFastEval, StoredNodeEval};
use crate::hash::StateHash;
use serde::Deserialize;
use std::collections::{BTreeMap, BTreeSet};

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct Candidate {
    hash_hi: u64,
    hash_lo: u64,
    signature: String,
    score: f64,
    hp_lost: i16,
    hp_recovered: i16,
    player_hp: i16,
    best_hp: i16,
    enemy_hp: i32,
    player_block: i16,
    alive: u8,
    reviving: u8,
    turn: i16,
    energy: i16,
    defense_hp: i32,
    optionality: i32,
    playable: u8,
    setup: i32,
    board: i32,
    max_dark: i32,
    poison_doom: i32,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct Pool {
    step: usize,
    width: usize,
    initial_max_hp: i32,
    candidates: Vec<Candidate>,
    csharp_selected: Vec<usize>,
    csharp_boundary_selected: Vec<usize>,
}

#[test]
fn dev06_t3_retains_the_same_candidates_as_csharp() {
    // Rust's accepted mid-turn rows before filtering, with the selection and signatures
    // emitted by the unchanged C# HotBeamRetention for those same rows.
    let pools: Vec<Pool> =
        serde_json::from_str(include_str!("fixtures/dev06-t3-retention.json")).unwrap();
    let mut differences = Vec::new();
    for pool in pools {
        let root = RootEvalBaseline {
            initial_player_max_hp: pool.initial_max_hp,
            ignore_long_term_rewards: true,
            ..Default::default()
        };
        let mut arena = NodeArena::default();
        let candidates: Vec<_> = pool
            .candidates
            .iter()
            .map(|row| {
                let mut node = SearchNode {
                    state_hash: StateHash::from_parts(row.hash_hi, row.hash_lo),
                    turn: row.turn,
                    fast_eval: StoredFastEval {
                        player_hp: row.player_hp,
                        player_max_hp: pool.initial_max_hp.try_into().unwrap(),
                        player_block: row.player_block,
                        projected_player_hp: row.best_hp,
                        cumulative_hp_lost: row.hp_lost,
                        recovered_hp: row.hp_recovered,
                        enemy_hp: row.enemy_hp,
                        alive_enemy_count: row.alive,
                        reviving_enemy_count: row.reviving,
                        energy: row.energy,
                        ..Default::default()
                    },
                    ..Default::default()
                };
                node.set_full_eval(&StoredNodeEval {
                    beam_rank_score: row.score,
                    effective_defense: row.defense_hp - i32::from(row.best_hp),
                    optionality_cards: row.optionality - i32::from(row.energy),
                    playable_hand_count: row.playable,
                    setup_score: row.setup,
                    board_investment: row.board,
                    max_dark_evoke: row.max_dark,
                    total_poison_and_doom: row.poison_doom,
                    ..Default::default()
                });
                let id = arena.push_node(node);
                let expected_signature = u64::from_str_radix(&row.signature, 16).unwrap();
                assert_eq!(
                    arena.build_prune_entry(id, &root, false).signature,
                    expected_signature
                );
                id
            })
            .collect();
        for (boundary, expected) in [
            (false, &pool.csharp_selected),
            (true, &pool.csharp_boundary_selected),
        ] {
            let selected = BeamRetentionPolicy::prune_wave_full(
                &mut arena,
                &candidates,
                pool.width,
                None,
                None,
                &root,
                false,
                false,
                false,
                boundary,
                false,
            );
            let selected_order: Vec<_> = selected.iter().map(|id| id.0 as usize).collect();
            assert_eq!(
                &selected_order, expected,
                "T3 step {} boundary={boundary} selection order",
                pool.step
            );
            let selected: BTreeSet<_> = selected_order.into_iter().collect();
            let expected: BTreeSet<_> = expected.iter().copied().collect();
            eprintln!(
                "T3 step {} boundary={boundary}: {} / {} seats. Includes #264: {}, #233: {}",
                pool.step,
                selected.intersection(&expected).count(),
                pool.width,
                selected.contains(&264),
                selected.contains(&233)
            );
            let count_signatures = |ids: &BTreeSet<usize>| {
                let mut counts = BTreeMap::new();
                for &id in ids {
                    *counts
                        .entry(pool.candidates[id].signature.as_str())
                        .or_insert(0) += 1;
                }
                counts
            };
            let rust_counts = count_signatures(&selected);
            let csharp_counts = count_signatures(&expected);
            if selected != expected || rust_counts != csharp_counts {
                differences.push(format!(
                "T3 step {} boundary={boundary}: {} shared / {} Rust / {} C# candidates, {} Rust / {} C# distinct signatures, max clones {} Rust / {} C#",
                pool.step,
                selected.intersection(&expected).count(),
                selected.len(),
                expected.len(),
                rust_counts.len(),
                csharp_counts.len(),
                rust_counts.values().max().unwrap(),
                csharp_counts.values().max().unwrap(),
            ));
            }
        }
    }
    assert!(differences.is_empty(), "{}", differences.join("\n"));
}
