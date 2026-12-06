# CombatSolver 开发笔记

这里只记录当前未发布的行为变化。发布定稿后将该批次完整移入历史卷。

## 药水路线

有炼制药水且没有 Sozu 的战斗中，两核保留仅能腾出药水槽的候选。Burst 触发两次炼制时，第二瓶可进入腾出的槽。是否使用原药仍由同一套阈值和终局库存价值决定。

两核判断是否搜索付费用药时，单独为可生成药水的库存算上界。满血没有回血空间，也不能把腾槽收益当成零。上界只决定是否搜索，不计入实际路线收益。

Rust 使用 C# 根请求携带的生成能力，随机选敌本身不算生成。旧请求缺少此字段时按未知处理。单束达到战损目标后独立检查库存上界，空腰带也能继续寻找划算的生成药胜线。

终局将血量、库存和免死折算为百分之一 HP 后，用 64 位整数合计，再收回已有的 32 位结果范围。极端掉血不会绕回成收益。瓶中仙女的实际回血仍从终局收益中扣除，并按原来的规则加计免死成本。

## Rust 战斗快照

ABI 2 的主机按原生顺序发送临时星费，每层保留费用以及出牌、回合结束两种过期标志。C# 桥在发送前核对 ABI。诊断快照入口可读旧录制的单层字段，旧字段无法还原多层顺序时会报告无法精确恢复。显式空序列表示没有临时星费。

Rust 搜索节点保留免死的遗物、药水回血来源和原有总量。Show Off 奖励和成长事件从搜索根起算，两项随节点打包恢复。生产捕获仍从零开始累计。

1.0.6 的 Var0 精度导入修复、Wither 回合末扣血对齐与 12 张动态计算牌差值去重见[历史卷 39](archive/development/volume-39.md)，玩家说明见[1.0.6 更新日志](releases/1.0.6-RELEASE_NOTES.md)。

1.0.5 的偷窃遭遇保牌保钱修复与 C# `HotKernel` 16 项语义对拍收口见[历史卷 38](archive/development/volume-38.md)，玩家说明见[1.0.5 更新日志](releases/1.0.5-RELEASE_NOTES.md)。

1.0.4 的原生 Rust 并行战斗内核集成（PR #278）、审计加固、直播 API 与离线批测升级见[历史卷 37](archive/development/volume-37.md)，玩家说明见[1.0.4 更新日志](releases/1.0.4-RELEASE_NOTES.md)。

1.0.3 的 STS2 v0.114.0 全量适配、发布安全加固与 30s/600s 求解时长调整见[历史卷 36](archive/development/volume-36.md)，玩家说明见[1.0.3 更新日志](releases/1.0.3-RELEASE_NOTES.md)。

1.0.2 的搜索策略调优、死循环消除与高风险战斗重算清零见[历史卷 35](archive/development/volume-35.md)，玩家说明见[1.0.2 更新日志](releases/1.0.2-RELEASE_NOTES.md)。

1.0.1 的遗物计数／局外成长全链路恢复与高风险重算清零见[历史卷 34](archive/development/volume-34.md)，玩家说明见[1.0.1 更新日志](releases/1.0.1-RELEASE_NOTES.md)。

1.0.0 的 HotKernel v2 新一代高速引擎、药水省血阈值与 0.113.1 全量适配见[历史卷 33](archive/development/volume-33.md)，玩家说明见[1.0.0 更新日志](releases/1.0.0-RELEASE_NOTES.md)。

0.50.1 本地定稿的智能药水修复及 PR #213、#224、#226 见[历史卷22](archive/development/volume-22.md)，玩家说明见[0.50.1 更新日志](releases/0.50.1-RELEASE_NOTES.md)。外部发布状态以对应标签及发布记录为准。

0.50.0 的 PR #207、PR #211、智能药水与组合补搜定稿及性能研究见[历史卷20](archive/development/volume-20.md)。其他记录见[归档索引](archive/development/README.md)。

0.51.0 的标准模式适配、请求预算显示和路线优化见[历史卷 23](archive/development/volume-23.md)，玩家说明见[0.51.0 更新日志](releases/0.51.0-RELEASE_NOTES.md)。

0.51.1 的恐惧／极速模式适配与实例状态修复见[历史卷 24](archive/development/volume-24.md)，玩家说明见[0.51.1 更新日志](releases/0.51.1-RELEASE_NOTES.md)。

0.51.2 的属性削减、诅咒持续时间和仪式兽修复见[历史卷 25](archive/development/volume-25.md)，玩家说明见[0.51.2 更新日志](releases/0.51.2-RELEASE_NOTES.md)。

0.51.3 的同牌多减益与部署异常修复见[历史卷 26](archive/development/volume-26.md)，玩家说明见[0.51.3 更新日志](releases/0.51.3-RELEASE_NOTES.md)。

0.51.4 的战斗逻辑与选牌续接修复见[历史卷 27](archive/development/volume-27.md)，玩家说明见[0.51.4 更新日志](releases/0.51.4-RELEASE_NOTES.md)。

0.51.5 的结算顺序与运行时交接修复见[历史卷 28](archive/development/volume-28.md)，玩家说明见[0.51.5 更新日志](releases/0.51.5-RELEASE_NOTES.md)。

0.51.6 的社区 PR 整合与日志上传修复见[历史卷 29](archive/development/volume-29.md)，玩家说明见[0.51.6 更新日志](releases/0.51.6-RELEASE_NOTES.md)。

0.51.7 的薄荷尖塔兼容与诊断取证修复见[历史卷 30](archive/development/volume-30.md)，玩家说明见[0.51.7 更新日志](releases/0.51.7-RELEASE_NOTES.md)。

0.51.8 的治疗补丁启动修复见[历史卷 31](archive/development/volume-31.md)，玩家说明见[0.51.8 更新日志](releases/0.51.8-RELEASE_NOTES.md)。

0.51.9 的愚者能力牌路线优化见[历史卷 32](archive/development/volume-32.md)，玩家说明见[0.51.9 更新日志](releases/0.51.9-RELEASE_NOTES.md)。
