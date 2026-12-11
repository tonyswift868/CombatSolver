# CombatSolver 测试入口

## 两核药水路线

`--verify-potion-economy <native|managed|rust> <mod-directory> <case>` 在同一个脱机原生根验证 Burst 加炼制药水的终局。用 `burst` 对拍腾槽，用 `keep` 验证收益不足时留药，用 `sozu` 验证无法补槽，用 `force`、`free` 和 `require` 核对强制、零价及至少一瓶。

`burst-max` 在满血根要求两核腾槽并净得 22 HP。`burst-max-keep` 验证原生留药路线和高价时的两核留药结果，净得 14 HP。

`rust growth-single` 验证空腰带单束仍带走 Clarity，并在原生净得 10 HP。`bench-normal` 和 `bench-boss` 使用纯随机选敌的满血胜线核对付费准入及节点数。

`extreme` 和 `fairy` 用原生终局验证大额掉血及自动免死的净值。C# 的 `centi` 和 Rust 的 `cargo test --offline --locked -p sts2-search --test integration_tests potion_centi` 核对算术边界。

## Rust 战斗快照 ABI 2

`cargo test --offline --locked -p sts2-ffi --test ffi_smoke` 覆盖旧快照、显式空序列、层顺序、星费扣除及来源和成长账的精确键与恢复。固定动作对拍通过离线宿主的 `--replay-fuzz <fixture> --rust-oracle <dll>` 复核原生星费、两种免死来源和 Show Off 增长。

## 当前版本门禁（1.0.9）

- **1.0.9**（无损上界剪枝与双轨智能早停、佩尔之泪／冰淇淋跨回合留费与 X 费评估、诅咒／状态／开局抉择优化、「更好世界线」提醒与战后常驻金色浮条、选牌遮挡超时修复、纯 C# 求解内核统一及多项语义与录制修复）：Release 发布构建（C# 0 错 0 警、`Assert-ReleaseConnectionMetadata` 通过）、`OfflineSearchHarness` 编译（0 错 0 警）、`OfflineSearchHarness --check-hot-layout`（19/19 PASS）、`verify-refactor-boundaries.ps1`（`REFACTOR_BOUNDARIES_OK`）、`verify-tools.py`（`TOOLS_OK`）、`verify-documentation.py`（`DOCUMENTATION_OK`）与 `run-independent-checks.py`（11/11 PASS）全部通过；玩家更新说明见 [1.0.9 更新日志](releases/1.0.9-RELEASE_NOTES.md)。
- **1.0.8**（实时预览与状态栏升级、搜索深度与混沌药水规划、多项语义与选牌修复）：Release 主工程与 `OfflineSearchHarness` 编译（0 错 0 警）、发布连接元数据校验（`Assert-ReleaseConnectionMetadata`）、`verify-refactor-boundaries.ps1`（`REFACTOR_BOUNDARIES_OK`）、`verify-documentation.py`（`DOCUMENTATION_OK`）、`run-independent-checks.py`（10/10 PASS）与 `OfflineSearchHarness --check-hot-layout`（11/11 PASS）全部通过；玩家更新说明见 [1.0.8 更新日志](releases/1.0.8-RELEASE_NOTES.md)。
- **1.0.7 集群黄金集基线**：Vast.ai 219 场全量黄金集（`Medium / 15s / DOP=4`）总胜场 `207/219 (94.5%)`（0 硬错 / 0 非计划重算 / 0 选牌错配 / 0 胜转败；`0.x` 同起点 98 场 `97/98`、`89.8%` 优或平；Holdout 同起点 31 场 `31/31`、`93.5%` 优或平；`1.x` `38/49`）、`--verify-strategy-policies`（31/31）、`--verify-hot-parity --dop 8`（Gate A 19/19、Gate B1 246 步/6 角色、Gate B2 DOP1==DOP8 + 严格前缀单调、Gate C `0.0 B/step`, `1,610,596 trans/s`），完整记录见 [1.0.7 交接手册](archive/performance/handoff-mac-1.0.7.md)。

## 离线与集群验证入口

- **本机秒级轻检（游玩期 `-m:2` / `--dop 2`）**：`OfflineSearchHarness.exe --check-hot-layout`、`--verify-hot-import`、`python -B tools\testing\run-independent-checks.py`、`pwsh -NoProfile -File tools\inspection\verify-refactor-boundaries.ps1`、`python -B tools\inspection\verify-tools.py`、`python -B tools\inspection\verify-documentation.py`。
- **Vast.ai 192 核分片门禁（严禁 `1w`）**：`python tools/search/vast_runner.py touchstone --workers 16 --dop 4`、`full219 --workers 24 --dop 4`、`gates-dop8`、`soak --workers 32 --dop 4`、`fuzz --workers 16 --dop 4`、`batch-bundles --workers 16 --dop 4`（完整说明见 [OFFLINE_SEARCH_HARNESS.md](OFFLINE_SEARCH_HARNESS.md)）。

## 当前矩阵命令

矩阵启动器只读取本节的平台原生命令；历史记录不作为自动执行清单。以下两项分别检查稳定根捕获 + `HotRootBundle` Pack/Unpack 往返合同，以及原版铁甲战士整场自动部署。需要当前游戏及 RitsuLib 路径，矩阵启动器统一管理实例并在结束时清理；**本机正在运行可见 `SlayTheSpire2.exe` 时严禁执行无头矩阵**。

```powershell
pwsh -NoProfile -File tools\testing\run-unattended-test.ps1 -ScenarioId COMBAT-ROOT-SNAPSHOT-CONTRACT -CharacterId IRONCLAD -EncounterId FUZZY_WURM_CRAWLER_WEAK -VerifyCombatRootSnapshot -StopAfterCombatRootSnapshotAssertion -HeadlessFastModeForTest Instant -TimeoutSeconds 120
pwsh -NoProfile -File tools\testing\run-unattended-test.ps1 -ScenarioId IRONCLAD-AUTO-DEPLOY-CONTRACT -CharacterId IRONCLAD -EncounterId FUZZY_WURM_CRAWLER_WEAK -VerifyCombatRootSnapshot -HeadlessFastModeForTest Instant -DeploymentFastModeForTest Instant -DeploymentInterActionDelaySecondsForTest 0 -TimeoutSeconds 120
```

```bash
./tools/testing/run-unattended-test.sh --scenario-id COMBAT-ROOT-SNAPSHOT-CONTRACT --character-id IRONCLAD --encounter-id FUZZY_WURM_CRAWLER_WEAK --verify-combat-root-snapshot --stop-after-combat-root-snapshot-assertion --headless-fast-mode-for-test Instant --timeout-seconds 120
./tools/testing/run-unattended-test.sh --scenario-id IRONCLAD-AUTO-DEPLOY-CONTRACT --character-id IRONCLAD --encounter-id FUZZY_WURM_CRAWLER_WEAK --verify-combat-root-snapshot --headless-fast-mode-for-test Instant --deployment-fast-mode-for-test Instant --deployment-inter-action-delay-seconds-for-test 0 --timeout-seconds 120
```

## 历史验证归档

`0.14.0`–`1.0.8` 全部分卷验证记录（含 PR #203 / #204 / #207 / #224、社区批次 B013 / Q010 / Q013 / Q015 与专项报告）已完整归档至 [测试入口历史索引](archive/testing/README.md)。

<a id="0491-日志站硬逻辑2026-10-04"></a><a id="开局药水补搜准入"></a><a id="手牌上限状态一致性pr-224"></a><a id="v01130-标准模式适配"></a><a id="0113-实例状态与-rng-问题包"></a><a id="0113-part-2恐惧与极速"></a><a id="0512-属性削减与诅咒持续时间"></a>
