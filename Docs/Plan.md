# StS2-Relay 2.0 总体架构与实施计划（Plan）

> **定位**：面向《杀戮尖塔 2》（`v0.115.0` 原版 4 人联机）的一站式联机稳定性大一统模组。
> **核心目标**：一个模组同时提供 **Steam / 局域网（LAN） / 直连 IP / 中继服务器（TCP+UDP 自动适配回落）** 四种联机通道，并在任意通道下实现 **“客机掉线保持对局、冻结等待上线、100% 零重打原位无缝接回（崩溃重启则自动 4x 静默追帧）+ 原版级不同步原位自愈”**。

---

## 1. 项目边界与设计原则

### 1.1 明确要做的核心能力
1. **启动安全门禁（零风险兜底）**：启动最早期自动检测冲突模组与游戏版本/关键符号签名；任一不满足即**自动禁用所有联机与战斗补丁**，并在主菜单弹出明确中文提示告知用户原因。
2. **四种联机传输统一抽象**：
   - **Steam**：保留原版好友邀请/大厅体验，叠加防离厅、绕过满员、动态扩槽与防陌生人抢位，使 Steam 也能支持战中无缝重连。
   - **局域网（LAN）**：基于 ENet + UDP 局域网广播自动发现房间，一键加入，免配 IP 端口。
   - **直连 IP（Direct IP）**：双栈 IPv4/IPv6 ENet 直连，适配公网 IP 或异地组网（Tailscale/ZeroTier 等）。
   - **中继服务器（Relay）**：自建单端口（TCP+UDP 同端口）中转服务器，支持 **每节点独立 TCP/UDP 自动探测、异构混连与零丢包动态回落**（不要求房间内所有人使用同一协议，只要服务器同时支持 TCP 与 UDP 即可）。
3. **客机掉线维持对局与无缝接回（冻结等待优先）**：
   - 短断网/切网/NAT 漂移：传输层无感续连 + 原版超时遮罩（带倒计时与断线玩家信息）。
   - 非战斗期长断线/退回主菜单/重启：分级阶梯重连 + 全套场景重载防炸护盾。
   - 战斗期长断线（客机未崩溃）：房主保留席位，推进至安全边界（`StableRoom`）并冻结等待；客机上线后下发压缩战斗态，事务性对账修复后 **100% 零重打原位恢复**。
   - 战斗期客机崩溃/强制重启：房主保留席位冻结等待；客机重启后凭重连票据回房，自动拉取房主 `CombatReplay` 以 **4x~8x 静默自动回放**至当前回合，末帧对账后无缝接管，无需手动重打。
4. **原版级不同步原位自愈**：
   - 拦截 `ChecksumTracker.CompareChecksums`，出现校验和分歧时**不再直接踢人**，改为全员冻结 + 房主下发快照（可靠信道+不可靠副信道分片）+ 客机按 `Stage-Project-Apply-Verify-Rollback` 事务模型原位修复后恢复。
   - 配合应用层丢包微恢复（`HostChoiceRecovery` 选牌/选项结果重拉 + `EndTurnRecovery` 结束回合重试），大幅降低弱网触发不同步的概率。
5. **原版 4 人与无 Steam 兼容**：
   - 严格保持原版 4 人联机定位，不引入 16 人 UI 侵入改造。
   - 保留现有 `StS2-Relay` 的无 Steam / 离线兼容能力（局域网/直连 IP/中继均不强制依赖 Steam 好友或所有权），同时统一跨模式身份与旧 Steam 多人存档槽位接管。

### 1.2 明确暂时不做（严控复杂度）
- **不做第三方角色/内容模组专项兼容**（不引入 `STS2HostCardAuthority` 中针对特定第三方模组的兼容补丁，也不做 `CombatModState` / `RelicRecovery` 的第三方 `[SavedProperty]` 深度反射恢复）。
- **不做外置 Coordinator Sidecar 进程**（不引入 `HostCoordinator.dll` 进程间通信；快照与重连票据轻量驻留内存与本地临时文件）。
- **不做客机掉线幽灵 AI 托管推进**（坚持“冻结等待原位接回”原则，避免 AI 推进导致客机原位状态彻底作废；超时后由房主手动决定继续等待或移除席位）。
- **不做 8/16 人扩容与聊天桥接**（专注原版 4 人核心体验）。
- **暂不做 QuickSL 无缝热重载**（保留架构扩展口，待核心联机与重连稳定后再评估）。

---

## 2. 启动安全门禁设计（Safety Gate）

在 `Entry.Init()` 中，**先于任何网络/战斗/大厅 Harmony 补丁执行**，采用“宁可安全停用，绝不破坏游戏”的原则：

### 2.1 冲突模组自动检测与禁用
扫描 `ModManager` 已加载模组清单及 `AppDomain.CurrentDomain.GetAssemblies()`：
- **硬冲突黑名单（命中即自动禁用本模组）**：
  - `DirectConnectIP`
  - `AutoReconnectMinCore`（及同系前缀 `AutoReconnect*`）
  - `STS2HostCardAuthority`
  - 可扩展匹配规则（同时检查 Mod ID、程序集名与典型核心类型名，防止改名/分支版漏检）。
- **禁用行为**：
  1. 设置全局静态状态 `ModGuard.State = DisabledByConflict`，记录所有命中的冲突模组名称与版本。
  2. **跳过全部业务 Harmony 补丁**（不修改传输、大厅、战斗、存档任何逻辑）。
  3. 仅挂载一个极轻量的只读 UI 钩子（`NMainMenu._Ready` 后置，独立 `try/catch` 包裹），玩家进入主菜单后弹出一次性清晰提示框，列出冲突模组清单并提示“StS2-Relay 已自动禁用，卸载/关闭冲突模组后重启生效”。

### 2.2 游戏版本与运行时符号自检
1. **版本门禁**：读取游戏运行时版本（对比 `SupportedGameVersion = "0.115.0"`，支持配置兼容白名单或严格校验）。
2. **关键符号探针（Runtime Preflight）**：校验核心目标类/方法/私有字段签名是否完整存在（如 `NetHost`、`NetClient`、`NetHostGameService._netHost`、`RunLobby`、`JoinFlow`、`ChecksumTracker.CompareChecksums`、`CombatManager`、`CombatReplayWriter._replay`）。
3. **分级降级策略**：
   - 若**游戏版本不匹配**或**核心传输/入口符号缺失**：整模组自动禁用并弹窗告知用户“当前游戏版本与模组不匹配，StS2-Relay 已自动安全禁用，请等待模组更新”。
   - 若版本匹配但仅某个**可选增强子模块**（例如 Steam 防离厅 IL 补丁、或某条自愈补丁）签名校验失败：依靠**按类独立 `try/catch` 挂载**仅禁用该子模块并写入诊断日志与状态角标，不影响其他模式正常联机。

---

## 3. 总体五层分层架构与目录规划

### 3.1 分层架构图
```text
┌──────────────────────────────────────────────────────────────────────┐
│ L5 交互与配置层 (UI / Settings / RoomBrowser / GuardNotice)           │
│    • 主菜单入口 & 模式选择器 (Steam / 局域网 / 直连IP / 中继服务器)   │
│    • 局域网自动发现列表 & 中继房间目录 (房间码 / 公开私密 / RTT)       │
│    • 重连进度遮罩 / 暂停倒计时与断线玩家提示 / 冲突与版本禁用弹窗       │
├──────────────────────────────────────────────────────────────────────┤
│ L4 原版级不同步原位自愈层 (Recovery)                                  │
│    • 丢包微恢复：HostChoiceRecovery / EndTurnRecovery                 │
│    • 事务性对账：VanillaCombatReconciler (Stage-Project-Apply-Rollback)│
│    • 双信道快照传输 (可靠整包 + 不可靠副信道分片抗队头阻塞)            │
├──────────────────────────────────────────────────────────────────────┤
│ L3 统一断线保活与无缝重连引擎 (Session / Reconnect)                   │
│    • SessionCoordinator (全局唯一暂停/冻结/恢复仲裁状态机)            │
│    • 5级渐进恢复：传输热续 -> 原位复用 -> 场景重载 -> 战中冻结原位对账 │
│                   -> 崩溃冷启动 4x Replay 自动追帧                     │
│    • 全套场景重载防炸护盾 (QuestionRoom / Hand / TopBar / Transition)  │
├──────────────────────────────────────────────────────────────────────┤
│ L2 统一网络适配与身份层 (NetCore / Identity)                          │
│    • 统一 NetHost / NetClient / IClientConnectionInitializer 接入     │
│    • KeepAlive 断线抑制代理 (DispatchProxy) + NetUpdatePump 过场泵    │
│    • WeakReference 自定义 INetMessage 注册表 (Z/ZZ 前缀防 ID 漂移)     │
│    • 统一身份与 4 级存档槽位解析器 (SteamID -> 设备ID -> 昵称 -> 弹窗) │
├──────────────────────────────────────────────────────────────────────┤
│ L1 多模传输引擎 (Transports)                                          │
│    • SteamTransport   : 原版 Steam + 防离厅/满员绕过/动态扩槽/防抢位  │
│    • DirectTransport  : 双栈 ENet + 超时展宽 + 僵尸 Peer 定时回收     │
│    • LanTransport     : 复用 DirectTransport + 多网卡 UDP Beacon 发现 │
│    • RelayTransport   : 异构 TCP/UDP 自适应中继 + 零丢包热回落 + 多播 │
└──────────────────────────────────────────────────────────────────────┘
```

### 3.2 代码仓库目录规划（演进现有 `StS2-Relay` 结构）
```text
StS2-Relay/
├── Plan.md                          # 本文档
├── shared/                          # [新增] 模组与服务端共享协议源码（消除双份 RelayWire.cs）
│   └── Protocol/
│       ├── RelayWire.cs             # 二进制帧与控制消息定义
│       ├── ReliableUdpEngine.cs     # 轻量单跳可靠 UDP 滑窗+SACK 引擎（零外部依赖）
│       └── RelayConstants.cs        # 协议版本、魔数、限额常量
├── server/                          # 中转服务器 (.NET 9 单文件自包含 Win/Linux)
│   ├── Program.cs
│   ├── ServerConfig.cs
│   ├── RelayServer.cs               # 拆分为清晰子模块，彻底修复并发与 LastSeen 缺陷
│   ├── RoomRegistry.cs              # O(1) 索引：RoomCode / RoomToken / PeerToken / Endpoint
│   ├── PeerTransportSession.cs      # 每节点独立 UDP/TCP 通道状态机与无缝回落
│   └── MulticastRouter.cs           # 逻辑帧多播扇出与异构协议转换
├── mod/
│   └── src/
│       ├── Bootstrap/               # Entry、ModGuard(冲突/版本自检)、PatchLoader(按类容错)
│       ├── Config/                  # 统一配置、IdentityManager、SaveSlotResolver
│       ├── NetCore/                 # NetServiceSwapper、KeepAliveProxy、NetMessageRegistry、NetUpdatePump
│       ├── Transports/
│       │   ├── Steam/               # SteamLobbyRetention、SteamCapacityGuard
│       │   ├── Direct/              # DirectNetHost、DirectNetClient、EnetHardening
│       │   ├── Lan/                 # LanBeaconBroadcaster、LanDiscoveryClient
│       │   └── Relay/               # RelayNetHost、RelayNetClient、RelayDualTransport、RelayDirectoryApi
│       ├── Session/                 # SessionCoordinator、ReconnectRunner、ReconnectTicketStore
│       │   ├── NonCombat/           # MenuRejoinFlow、ClientRunPreserver、ReloadGuards/*
│       │   └── Combat/              # CombatSeatRetainer、CombatInPlaceRejoin、CombatReplayRebuild
│       ├── Recovery/                # HostChoiceRecovery、EndTurnRecovery、VanillaCombatReconciler
│       └── Ui/                      # HostModeSelect、JoinRoomScreen、ReconnectOverlay、GuardNoticeModal
└── tests/
    ├── PatchProbe/                  # 升级为全量补丁/字段/IL 目标自动巡检器
    ├── ProtocolTests/               # [新增] 单元测试：ReliableUdpEngine、TCP/UDP回落、存档槽位解析
    └── RelaySmoke.ps1               # 升级冒烟：增加异构混连(房主UDP+客机A UDP+客机B TCP)与运行中断线回落测试
```

---

## 4. L1/L2 多模统一传输层详细设计

### 4.1 统一接入游戏网络层
摒弃当前 `StS2-Relay` 依赖固定端口 `33771` 的本地 Loopback ENet 代理模式，全面升级为与 StS2 原生对齐的传输抽象：
- **房主侧**：自定义传输（`DirectNetHost` / `RelayNetHost`）直接继承 `MegaCrit.Sts2.Core.Multiplayer.Transport.NetHost`，经统一 `HostLauncher` 注入 `NetHostGameService._netHost`。
- **客机侧**：自定义传输（`DirectNetClient` / `RelayNetClient`）直接继承 `NetClient`，实现 `IClientConnectionInitializer`（`PlatformType.None`）接入原版 `JoinFlow`。
- **线程安全约定**：所有后台网络线程的收包与断线事件只入 `ConcurrentQueue<Action>`，统一在 Godot 主线程的 `NetHost.Update()` / `NetClient.Update()` 中派发给 `INetHandler`。
- **无 Steam 隔离**：所有 `Steamworks` 调用集中封装在 `[MethodImpl(MethodImplOptions.NoInlining)]` 辅助类中，确保非 Steam 环境不会触发 JIT `TypeLoadException`。

### 4.2 四种模式详细策略
1. **Steam 模式**
   - 直接走原版 `SteamHost`/`SteamClient`。
   - 接入 `SteamLobbyRetention`：战中/可恢复断线时阻止客机调用 `LeaveLobby`；重连遇到 `EChatRoomEnterResponse == LobbyFull (4)` 时核验原房主与自身成员资格后放行；房主等待窗口临时将大厅设为 `FriendsOnly` 并按需上调成员上限，同时在 `SteamHost.IsInLobby` 拒绝非本局席位玩家加入。
2. **直连 IP 模式**
   - 基于 Godot `ENetConnection` 实现 `DirectNetHost` / `DirectNetClient`，支持 `0.0.0.0` / `::` 双栈绑定与可配置端口。
   - 集成 ENet 加固策略：展宽超时（`SetTimeout(32, 45000, 60000)`）、握手期过滤陈旧战斗包、定时清理死连接与超时半开槽位（`state == 0 / 9` 或长期 `state == 2`）。
3. **局域网（LAN）模式**
   - 数据面 **100% 复用直连 IP 的 `DirectNetHost`/`DirectNetClient`**（自动绑定动态可用端口或用户配置端口）。
   - 控制面新增 `LanBeaconBroadcaster` / `LanDiscoveryClient`（默认 UDP 广播端口 `39001`）：
     - 房主每 1.5s 遍历本机所有活跃 IPv4 网卡向对应子网广播地址发送房间元数据（房间名、房主名、ENet 端口、人数/4、是否开局、是否接受重连、模组版本）；
     - 客机在加入页“局域网”标签实时展示可用房间与延迟，点击直连；同时显示手动输入局域网 IP 入口作为受限网络兜底。
4. **中继服务器模式：TCP/UDP 异构双栈自动适配与零丢包回落**

这是本模组网络层的核心创新设计：

```text
  房主 (自动协商: UDP 优先)           客机 A (公网通畅: UDP)      客机 B (校园网禁UDP: 自动回落 TCP)
         │                                     │                                │
   [UDP + 轻量SACK]                      [UDP + 轻量SACK]                  [TCP 长度帧]
   (TCP控制面保活/兜底)                   (TCP控制面保活/兜底)               (控制+数据复用)
         └─────────────────┬───────────────────┴────────────────────────────────┘
                           ▼
            ┌──────────────────────────────────────┐
            │    StS2-Relay Server (单端口 39000)   │
            │  • TCP Listener + UDP Socket 共用端口  │
            │  • 逻辑帧路由器：按各节点当前 ActiveMode │
            │    独立封装发送 (UDP 或 TCP)，互不干扰 │
            │  • HostMulticast：房主发1次，服务器扇出 │
            └──────────────────────────────────────┘
```

- **为什么能做到“不要求所有人一致，只要服务器支持”？**
  - 中继服务器不再透传不透明的 ENet 原始包，而是路由**标准逻辑游戏帧**：
    `(roomToken, fromPeerId, targetMask, channel, transferMode [Reliable|Unreliable], seq, payload)`。
  - 每个连接节点（房主或任一客机）在服务端对应一个独立的 `PeerTransportSession`，维护自己的 `ActiveDataMode ∈ { Udp, Tcp }`。
  - 节点上线流程：
    1. 先建立 **TCP 长连接**完成认证、建房/进房与能力协商（服务端返回 `Capabilities = SupportsUdp | SupportsTcp | SupportsMulticast`）。
    2. 只要服务端支持 UDP 且用户未手动强制 TCP，节点在后台发送带 `sessionToken` 的 **UDP 探针**（3 次，总超时 ≤ 1.5s）：
       - **探针通过** → 该节点数据面激活 `Udp` 模式；
       - **探针失败** → 该节点静默留在 `Tcp` 模式（日志与 UI 角标显示 `中继(TCP)`，玩家无感知）。
- **UDP 模式的可靠性与零丢包动态回落（`Udp -> Tcp`）**：
  - 因为 `RelayNetHost`/`RelayNetClient` 需保证 `NetTransferMode.Reliable` 绝不丢包且有序，我们在 `shared/Protocol/ReliableUdpEngine.cs` 实现极简、零外部依赖的**单跳可靠 UDP 引擎**（仅负责 `节点 <-> 中转服务器` 这一跳）：
    - `Unreliable` 帧（鼠标/心跳/重发辅助）：直接发单 UDP 包，零阻塞。
    - `Reliable` 帧：单调递增 `uint seq` + 轻量发送滑窗 + 接收方累计 ACK & 32-bit SACK 位图 + 快速重传；支持 NAT 端口变化时凭 `sessionToken` 无感重绑。
  - **运行中自动回落（UDP 突然中断 → 切 TCP 且不掉线）**：
    - 当 UDP 连续 1.5s 收不到服务端 ACK/心跳，而常驻 TCP 控制连接仍然存活时，节点立刻通过 TCP 发送 `switch_transport(mode=tcp, lastReceivedSeq)`，并将滑窗内未确认的 `Reliable` 帧**原封不动改由 TCP 重发**；
    - 接收端按 `seq` 去重，确保 **0 丢包、0 重复、0 断线**；
    - 后台可低频（每 30s）探测 UDP 是否恢复，支持平滑回切或保持 TCP 直至本局结束（默认切到 TCP 后保持稳定，避免震荡）。
- **中继治理与存量 Bug 清理**：
  - 房主多播合并（`HostMulticast`）：同一帧给多名客机发相同 payload 时，房主仅上行 1 份，服务端按各客机当前模式（UDP 或 TCP）分别扇出。
  - 房间体验：6 位房间码、`ReclaimToken`（重开/重连保码）、公开/密码（私密）可见性、房间目录 RTT 测速、开局后允许原槽位凭重连票据重新接入。
  - **顺手彻底修掉现有 `RelayServer.cs` 问题**：
    - 移除 `HostData` 分支错误刷新 `client.LastSeen` 的 Bug；
    - 全部房间/客机集合读写严格收口到 `RoomRegistry` 锁内，消除无锁遍历与 `O(N)` 扫描；
    - 所有 `HostData` / `ClientData` 统一携带 `sessionToken` 校验（杜绝仅靠 `IPEndPoint` 匹配导致 NAT 漂移丢包或伪造）；
    - 修复 IPv6 UDP、连接关闭后无限重连、`RelayHostPeer` 泄漏与加入页空房间文案死分支。

### 4.3 统一身份与跨模式存档槽位解析
- 每个客户端在本地持久化一份 `PlayerProfile`（`DevicePlayerId` + 自定义昵称）；Steam 可用时额外记录 `SteamId`。
- 读取多人存档开房时，统一按 **4 级优先级**匹配回局槽位：
  1. 精确 `SteamId` 匹配；
  2. 持久化 `DevicePlayerId` 匹配；
  3. 唯一昵称匹配（消除“未识别玩家”撞名）；
  4. 仍无法唯一确定时，弹出**手动认领槽位选择窗**（绝不盲目覆盖或直接死路拒绝）。

---

## 5. L3 统一断线保活与无缝重连引擎（核心设计）

### 5.1 全局会话协调器（`SessionCoordinator`）
为了防止“短断网暂停”、“战中重连冻结”、“不同步原位自愈”三种机制互相抢占 `CombatManager.Pause` / `SceneTree.Paused` 造成永久死锁，设立**唯一仲裁状态机**：
- 状态枚举：`Running` → `TransportPaused`（短暂网络抖动） / `CombatReconnectHold`（战中席位保留冻结） / `DesyncHealingHold`（不同步事务修复） / `SceneReloading`（非战中重载）。
- 任意子系统申请冻结必须向 `SessionCoordinator` 抢占带优先级的 `HoldLease`：
  - 优先级：`SceneReloading > CombatReconnectHold > DesyncHealingHold > TransportPaused`。
  - 统一记录原始暂停状态并拦截原版 `Unpause`，确保高优先级事务释放前，低优先级回调无法提前解冻。

### 5.2 五级渐进恢复漏斗（追求 100% 零重打原位接回）

```text
客机断线
  │
  ├─ [Level 0] 传输层短暂中断 (<宽限, 默认 5 分钟, 或 UDP->TCP 热回落成功)
  │     └─ 双方显示暂停遮罩(含断线玩家名与倒计时) -> 链路恢复 -> 0 感知继续
  │
  ├─ [判断：当前是否处于战斗中？]
  │
  ├─▶【非战斗期】(大地图 / 事件 / 商店 / 休息 / 宝箱 / 奖励)
  │     ├─ [Level 1] 原位复用连接 / 热替换 NetClientGameService
  │     │     └─ 校验 NumReloads 一致 -> 零场景重建直接恢复
  │     └─ [Level 2] 保活场景重载 (含客户端退回主菜单或重启后重连)
  │           └─ KeepAliveProxy 保活清旧局 -> NetUpdatePump + SetBufferMessages(true)
  │              -> 启用全套防炸护盾 -> SetUpSavedMultiplayer + LoadRun -> 刷出缓冲包恢复
  │
  └─▶【战斗期】(核心承诺：不重开、不重打、冻结等待接回)
        │  房主侧：保留席位，不踢出！若处于回合切换中，仅补齐就绪信号推进到
        │          StableRoom 安全边界(玩家回合、ActionExecutor 空闲)后全局冻结等待，
        │          显示「正在等待 XXX 重连」横幅与手动放弃/继续等待选项。
        │
        ├─ [Level 3] 客机进程仍存活（未崩溃）→ 战中原位对账接回
        │     ├─ 客机拦截 RunLobby.OnDisconnected，不退回主菜单，原地冻结战斗画面并自动重试连接
        │     ├─ 重连握手：改写 ClientRejoinResponseMessage 仅传压缩战斗态（跳过庞大 SerializableRun）
        │     ├─ 核验 5 个原生游标 + 原生校验和 + 扩展状态摘要；如有轻微偏移则运行事务性原位对账
        │     └─ 确认一致 -> 房主解除冻结 -> 【100% 零重打、零回放原地继续出牌！】
        │
        └─ [Level 4] 客机崩溃 / 强制重启进程（或游标已分歧无法原位复用）→ 4x 静默 Replay 追帧
              ├─ 战中自动落盘轻量重连票据 (模式/地址/房间码/Seed/Floor/NetId)
              ├─ 客机重启进入游戏后，一键触发重连（或主菜单弹窗提示“检测到未结束对局，是否重连”）
              ├─ 房主打包发送 CombatReplayWriter._replay (入场存档 + 全部战斗操作事件 + 5 个原生游标)
              ├─ 客机静默载入战斗入场态，禁用对外发包与校验上报，以 4x~8x 速度自动重演全部操作
              └─ 回放结束 -> 与房主末帧事务对账一致 -> 房主解除冻结 -> 【零手动重打无缝接管！】
```

### 5.3 必须完整移植的场景重载防炸护盾（来自 `AutoReconnectMinCore` & `DirectConnectIP`）
无论 Level 2 还是 Level 4 触发 `LoadRun`，都必须套用 RAII `using` 护盾作用域：
1. **`QuestionRoomResolveGuard`**：拦截 `LoadIntoLatestMapCoord(null)`，按 `CurrentMapPointHistoryEntry` 还原已确定的 `?` 房事件/遭遇，杜绝重连重随 RNG。
2. **`SceneHandReloadGuard`**：切场景前主动释放 `NPlayerHand` 所有卡牌焦点与 Hitbox，重载期屏蔽迟到的 `OnHolderUnfocused` 回调，防止 Godot 已销毁节点崩溃。
3. **`AsyncWaitCancelGuard`**：Hook `Cmd.WaitInternal` 挂代际 `CancellationToken`，场景切换时立即取消所有残留动画/等待协程。
4. **`TransitionGuard` & `TopBarPreserver`**：外层统一单次 `FadeOut/FadeIn`，屏蔽内层嵌套渐变死锁，并缓存/还原顶栏层数与房间图标防闪烁。
5. **`TreasureRoomHandNullGuard`**：守护 `LocalContext.NetId == null` 窗口期的 UI 输入空引用。
6. **`AlignNumReloads` & `CombatStateSynchronizer` 旁路**：重载后强制对齐私有的 `RunManager._numReloads`，加载期间临时关闭 `CombatStateSynchronizer.IsDisabled` 并在 `finally` 恢复。

---

## 6. L4 原版级不同步原位自愈设计（克制精简版）

严格遵循你的要求：**实现原版不同步原位自愈，但暂不引入复杂第三方模组状态反射与外置进程**。

### 6.1 丢包预防与微恢复（减少 80% 假不同步）
1. **`HostChoiceRecovery`（选项结果重拉）**：房主缓存最近 128 条 `NetPlayerChoiceResult`；客机 `WaitForRemoteChoice` 等待超 2 秒时通过不可靠信道主动重拉并预取相邻选项，通过游戏原生 `ReceiveReplayChoice` 注入。
2. **`EndTurnRecovery`（结束回合防丢包）**：监控本地玩家的 `EndPlayerTurnAction`. 2 秒后若仍在同一回合的出牌阶段, 且该玩家尚未进入结束回合状态, 则在主线程通过 `ActionQueueSynchronizer.RequestEnqueue` 重试. 取消结束回合会立刻作废这次监视, 避免把上一回合的重试打到下一回合. 客机在回合切换瞬间掉线时, 房主为保留席位补齐 `ReadyToBeginEnemyTurnAction`, 保证战斗平滑到达 `StableRoom` 冻结边界不卡死.
3. **`RoomRewardSync`（房间/事件游标对齐）**：在事件退出与房间切换边界清理残留的已完成 `_receivedChoices` 并对齐游标，消除原版已知的游标偏移不同步。

### 6.2 事务性原位自愈（精简版 `VanillaCombatReconciler`）
- **触发时机**：Harmony Prefix 拦截 `ChecksumTracker.CompareChecksums`。房主发现校验和分歧时返回 `false`（**阻止原版直接踢人断线**），向 `SessionCoordinator` 申请 `DesyncHealingHold` 冻结全局。
- **双信道快照传输**：
  - 房主捕获当前权威原版战斗快照（`NetFullCombatState` + 原版牌堆精确顺序/卡牌运行时基础属性 + 怪物 `MoveStateMachine` 意图快照），压缩打包；
  - 同步走 **可靠信道发送完整包 + 不可靠副信道分片重发**，防止因可靠队列阻塞导致修复包本身卡死。
- **事务性修复协议（`Stage-Project-Apply-Verify-Rollback`）**：
  1. **Stage & Project**：仅针对**原版核心战斗模型**收集差量变更列表 `List<Mutation(Apply, Restore)>`：
     - 生物：MaxHP、CurrentHP、Block、原版 Power 增删与层数；
     - 玩家：Energy、Stars、Gold、5 大牌堆（Draw/Hand/Discard/Exhaust/Play）的卡牌成员与精确顺序、原版卡牌运行时费用/升级/关键词状态；
     - 怪物意图：`MoveStateMachine` 当前状态、`NextMove`、眩晕标记。
     - 在**投影副本**上先模拟全部变更，预先验证 `GenerateChecksum(projected) == hostChecksum`。若连投影都不一致（说明存在超出原版范围的复杂分歧），**立即放弃修复，零副作用**，回落到 Level 4（4x Replay 重建）或弹窗告知玩家。
  2. **Apply & Post-Verify**：顺序执行 `Apply()`，重新计算真实校验和；若失败或抛异常，在 `finally` 中**严格逆序执行 `Restore()` 原子回滚**。
  3. **UI 刷新与恢复**：刷新本地手牌 `NPlayerHand` 与怪物意图 `NCreature.RefreshIntents()`，回复确认帧，房主全员解冻继续战斗。

---

## 7. UI / UX 交互规划

保持轻量、贴合原版美术风格，不引入重型外部 UI 依赖（不强依赖 `RitsuLib`/`JmcModLib`）：
1. **主菜单安全状态**：
   - 正常加载：右下角保留轻量入口「联机中心 / 设置」，显示当前模式与版本状态；
   - 冲突或版本不匹配：主菜单弹出清晰**安全禁用弹窗**，直接给出原因与处理建议。
2. **创建房间（Host Mode Selector）**：
   - 拦截“多人游戏 → 创建/继续”入口，弹出简洁 4 选 1 面板：**Steam / 局域网 / 直连 IP / 中继服务器**。
   - 中继模式下支持填写房间名、可见性（公开 / 密码私密），建房后在大厅顶部显示 **6 位房间码（支持一键复制 & 主播模式隐藏）** 与当前传输标签（`UDP` / `TCP`）。
3. **加入房间（Unified Join Screen）**：
   - 顶部提供 4 个切换标签：**Steam 好友 / 局域网（自动扫描） / 直连 IP / 中继房间**；
   - 中继页支持列表浏览（显示房间名、人数、延迟 RTT、是否“断线可重连”）+ 输入 6 位房间码直入；
   - 检测到本地有未结束的战中重连票据时，顶部高亮显示**「检测到中断的对局，一键重连」**横幅。
4. **局内断线与自愈交互**：
   - 短断网暂停：复用原版 `NMultiplayerTimeoutOverlay`，并叠加显示**具体断线玩家名 + 当前通道状态 + 倒计时**；
   - 战中等待重连：房主与在线队友看到非阻塞式状态面板（“正在等待 [玩家名] 重连回局… [已等待 00:42]”），提供房主手动按钮（继续等待 / 放弃等待并移出席位）；
   - 客机重连遮罩：清晰展示当前处于哪一阶段（连接中 / 校验对局 / 原位同步中 / 4x 自动回放追帧中 + 进度条）与可操作提示。

---

## 8. 分阶段实施路线图（Milestones）

严格按阶段迭代，**每一阶段都必须独立可编译、可自动化验证、可进游戏联机验收**，杜绝“大爆炸重写”：

### Phase 0：安全门禁、工程基建与存量 Bug 根治
- **目标**：建立安全底座，把现有 `StS2-Relay 1.1.0` 的并发与断线 Bug 清零。
- **核心任务**：
  1. 实现 `ModGuard`：冲突模组检测（`DirectConnectIP`、`AutoReconnectMinCore`、`STS2HostCardAuthority`）+ 游戏版本与符号自检 + 主菜单安全禁用弹窗。
  2. 将 `Entry.cs` 改为**按类隔离 `try/catch` 补丁装载器**，扩展 `tests/PatchProbe` 覆盖所有新增目标方法与字段。
  3. 抽出 `shared/Protocol`，消除 `mod/` 与 `server/` 的代码重复与版本号硬编码。
  4. 修复现有 `RelayServer.cs`：`HostData` 误刷 `client.LastSeen`、无锁集合访问、`O(N)` 扫描、`RelayHostPeer` 泄漏与空房间提示 Bug。
- **验收标准**：同时放入冲突模组或改坏目标版本时能 100% 自动禁用并弹窗；`PatchProbe` 全绿；现有服务端冒烟通过。

### Phase 1：多模传输统一骨架（Steam / LAN / 直连 IP / 异构 TCP-UDP 中继）
- **目标**：打通 4 种连接方式，并实现中继服务器的每节点独立 TCP/UDP 自适应与零丢包回落。
- **核心任务**：
  1. 实现 `shared/Protocol/ReliableUdpEngine.cs`（轻量滑窗 + SACK）与 `ProtocolTests` 单元测试（覆盖丢包、乱序、重复、NAT 端口变化、UDP→TCP 无损迁移）。
  2. 重构 `server/` 为逻辑帧路由架构（`RoomRegistry` + `PeerTransportSession` + `MulticastRouter`），支持房间码、`ReclaimToken`、公开/私密、RTT 探针、开局后票据回房。
  3. 实现 `DirectNetHost`/`DirectNetClient`（双栈 ENet + `CheckpointTransport` 僵尸 Peer 清理）与 `LanBeaconBroadcaster`/`LanDiscoveryClient`。
  4. 实现 `RelayNetHost`/`RelayNetClient`（原生继承 `NetHost`/`NetClient` + `HostMulticast` + 自动 UDP/TCP 适配与热回落）。
  5. 升级 `IdentityManager` + 4 级 `SaveSlotResolver`，完成主菜单模式选择与 4 标签加入页 UI。
- **验收标准**：4 种模式均可正常开房、进房、读旧档联机；自动化冒烟证明**房主 UDP + 客机 A UDP + 客机 B 强制/禁 UDP 回落 TCP** 同房稳定互通，且运行中切断某客机 UDP 自动热切 TCP 不掉线。

### Phase 2：统一会话协调器 + 非战中全场景无缝重连 + Steam 留厅加固
- **目标**：实现 `SessionCoordinator`、短断网暂停升级、任意传输下的非战斗期无缝重连。
- **核心任务**：
  1. 实现 `SessionCoordinator`、`KeepAliveProxy`（`DispatchProxy`）、`NetUpdatePump`、`NetMessageRegistry`（`WeakReference` + `Z` 前缀防 ID 漂移）。
  2. 实现 6 阶段 `ReconnectRunner` 与 Level 0/1/2 恢复逻辑（原位复用 → 保活热替换 → 场景重载）。
  3. 完整接入场景重载防炸护盾（`QuestionRoomResolveGuard`、`SceneHandReloadGuard`、`AsyncWaitCancelGuard`、`TransitionGuard`、`TopBarPreserver`、`TreasureRoomHandNullGuard`、`AlignNumReloads`）。
  4. 实现 `SteamLobbyRetention` 与 `SteamCapacityGuard`（Steam 模式防离厅与绕过满员）。
  5. 升级暂停遮罩（渲染断线玩家名、通道状态、倒计时）与重连进度遮罩。
- **验收标准**：在 Steam / LAN / 直连 IP / 中继 4 种模式下，非战斗期（含 `?` 房、商店、宝箱、奖励页）拔网线、退回主菜单、强杀游戏重启均可无缝接回原局，无 UI 报错或房间重随。

### Phase 3：战中保活原位接回（Level 3）+ 崩溃 4x Replay 重建（Level 4）
- **目标**：完整兑现“客机战中掉线不踢人、冻结等待、上线 100% 零重打原位接回；崩溃重启 4x 自动追帧”的核心承诺。
- **核心任务**：
  1. 实现 `CombatSeatRetainer`：战中客机掉线拦截（房主不踢人、客机不退主菜单），集成 `EndTurnRecovery` 补齐回合切换就绪信号，平稳冻结在 `StableRoom` 安全边界，展示“等待重连”状态板。
  2. 实现 Level 3 `CombatInPlaceRejoin`：精简版 `ClientRejoinResponseMessage`（仅传压缩战斗态）、5 游标 + 校验和比对、轻微偏移原位对齐后全员解冻。
  3. 实现 `ReconnectTicketStore` + Level 4 `CombatReplayRebuild`：战中持久化轻量重连票据；客机崩溃重启回连后，房主下发 `CombatReplayWriter._replay`，客机静默 4x~8x 回放并末帧校验后接管。
- **验收标准**：
  - 战中拔网线 60 秒后恢复 → 房主冻结等待，客机零回放、零重打停在原回合继续出牌；
  - 战中直接 `Taskkill` 杀掉客机进程再重启游戏点击重连 → 几秒内自动 4x 演回断线回合无缝接管，血量/手牌/能量/怪物意图 100% 一致。

### Phase 4：原版级不同步原位自愈与丢包微恢复
- **目标**：解决弱网丢包与偶发原版不同步踢人痛点，完成最终大一统闭环。
- **核心任务**：
  1. 实现 `HostChoiceRecovery`（128 条环形缓存 + 2s 超时重拉与预取）与 `RoomRewardSync`（事件/奖励游标对齐）。
  2. 实现精简原版版 `VanillaCombatReconciler`：拦截 `ChecksumTracker.CompareChecksums`，经 `SessionCoordinator` 冻结全员，双信道（可靠+不可靠分片）传快照，按 `Stage-Project-Apply-Verify-Rollback` 事务修复原版生物/玩家/5 牌堆/原版能力/怪物意图并校验提交。
  3. 当原版对账投影发现无法原位修复时，自动降级引导至 Level 4（4x Replay 重建），形成完整兜底闭环。
- **验收标准**：人工注入单端血量/手牌/能量偏移触发校验和分歧时，游戏不再断线踢人，而是在 1~2 秒内自动冻结、原位修复校验和一致并继续战斗；注入故意无法修复的非法状态时能干净回滚零崩溃。

---

## 9. 测试与质量验证矩阵

| 层级 | 工具/形式 | 覆盖重点 |
|---|---|---|
| **编译与签名门禁** | `tests/PatchProbe` + `scripts/build.ps1` | 真实加载 `sts2.dll` 校验全部 Harmony 目标、私有字段与 IL 锚点，游戏更新第一时间暴露破坏点。 |
| **协议与核心单测** | `tests/ProtocolTests` (`dotnet test`) | `ReliableUdpEngine` 丢包/乱序/重传/NAT 重绑、UDP→TCP 热回落去重、4 级存档槽位匹配、冲突模组检测规则。 |
| **服务端集成冒烟** | `tests/RelaySmoke.ps1` | 单端口 TCP+UDP 并发建房/目录/房间码、**异构混连（房主 UDP + 客机 A UDP + 客机 B TCP）**、运行中断 UDP 回落 TCP、多播扇出、断线暂停与开局后重连票据回房。 |
| **端到端实机回归** | 双开 / 局域网双机 / 云中继实机验收 | 1) 冲突模组自动禁用弹窗；2) 4 模式互通；3) 非战中 `?` 房/商店/奖励断线重连；4) 战中长断线原位接回；5) 战中强杀客机重启 4x 追帧接回；6) 模拟不同步原位自愈。 |

---

## 10. 参考项目关键文件溯源（按图索骥）

开发各模块时可优先对照 `peek/` 中已验证的底层切入点（吸收原理与踩坑经验，按本架构干净重写）：

| 本项目模块 | 核心参考来源（`peek/`） | 重点吸收内容 |
|---|---|---|
| 原生传输注入与多播中继 | `DirectConnectIP/Network/Relay/RelayHost.cs`<br>`DirectConnectIP/Network/DirectHost.cs`<br>`DirectConnectIP/Patches/Menu/ServerLauncher.cs` | `NetHost`/`NetClient` 子类化、`NetHostGameService._netHost` 注入、主线程队列派发、`HostMulticast` 合并、房间码与 `ReclaimToken` |
| ENet 加固与僵尸连接回收 | `STS2HostCardAuthority/CheckpointTransport.cs` | ENet 超时展宽、握手期滤包、死 Peer 定时回收 |
| Steam 留厅与扩槽 | `STS2HostCardAuthority/ReconnectSteamLobby.cs`<br>`STS2HostCardAuthority/SteamReconnectCapacity.cs` | 阻止 `LeaveLobby`、`LobbyFull` 绕过、临时改 `FriendsOnly`、防陌生人抢位 |
| 保活代理、过场泵与消息注册 | `DirectConnectIP/QuickSl/DisconnectSuppressingNetServiceProxy.cs`<br>`AutoReconnectMinCore/Net/NetServiceSwapper.cs`<br>`AutoReconnectMinCore/MenuRejoin/NetUpdatePump.cs`<br>`AutoReconnectMinCore/Net/NetMessageRegistry.cs` | `DispatchProxy` 吞掉 `CleanUp` 期间的 `Disconnect`、`WeakReference` 绑定重注册、过场网络帧泵 |
| 非战中重连与防炸护盾 | `AutoReconnectMinCore/ReconnectRunner.cs`<br>`AutoReconnectMinCore/MenuRejoin/MenuRejoinFlow.cs`<br>`AutoReconnectMinCore/QuestionRoomResolvePatch.cs`<br>`AutoReconnectMinCore/Reload/RejoinSceneReloadGuard.cs`<br>`DirectConnectIP/QuickSl/QuickSlAsyncGuard.cs` | 6 阶段状态机、4 级阶梯重连、`?` 房防重随、手牌焦点清理、异步 `Cmd.WaitInternal` 取消、`_numReloads` 对齐 |
| 战中原位接回 & 4x Replay 重建 | `STS2HostCardAuthority/CombatReconnect.cs`<br>`STS2HostCardAuthority/CombatRestart.cs`<br>`AutoReconnectMinCore/Combat/CombatTurnSnapshots.cs` | `StableRoom` 安全边界冻结、精简版 `ClientRejoinResponseMessage`、`CombatReplayWriter._replay` 4x 自动重演、怪物 `MoveStateMachine` 快照 |
| 丢包微恢复与原版事务自愈 | `STS2HostCardAuthority/HostChoiceRecovery.cs`<br>`STS2HostCardAuthority/EndTurnRecovery.cs`<br>`STS2HostCardAuthority/RoomRewardSync.cs`<br>`STS2HostCardAuthority/PassiveCombatRecovery.cs` | 选牌结果重拉、带 `UndoActionId` 的结束回合重试、可靠+不可靠副信道分片、`Stage-Project-Apply-Verify-Rollback` 事务模型 |
| 容错补丁与无 Steam 隔离 | `AutoReconnectMinCore/CoreEntry.cs`<br>`DirectConnectIP/Helpers/ModConfigManager.cs` | 按类 `try/catch` 挂载 Harmony、Steamworks `NoInlining` 隔离 |
