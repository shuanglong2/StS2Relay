# 杀戮尖塔 2 联机优化

这是一个面向《杀戮尖塔 2》`v0.115.0` 的联机模组, 在主菜单的“联机优化设置”里选择 Steam, 局域网, 直连 IP 或中继服务器. 不需要安装 BaseLib 或 RitsuLib. 如果已经装了, 同一份设置也会出现在 BaseLib 的模组设置里, RitsuLib 会镜像那一页. 与 DirectConnectIP, AutoReconnect, STS2HostCardAuthority 同时加载时, 本模组会停用联机补丁并在主菜单说明原因. 它包含:

- 游戏内设置: 开启联机优化, 联机通道, 服务器地址, 端口, 昵称, 以及中继连接测试.
- 中转房间目录: 联机加入页面只显示当前服务器上可加入的房间.
- 四种通道: Steam, 局域网, 直连 IP, 中继服务器. 中继按节点独立探测 UDP, 失败则留在 TCP, 运行中 UDP 中断会回落到 TCP.
- 短暂断网保护: 任一玩家连接变差时暂停游戏并显示游戏原版网络超时遮罩, 恢复后继续.
- 断线保活: 战中客机掉线时房主保留席位并冻结等待; 客机可原位接回, 崩溃重启后按战斗回放追帧.
- 非战斗回退: `?` 房间, 商店, 火堆和战斗结束战利品阶段有人掉线时全队冻结, 重连后自动 SL 回到该房间检查点. 局内可用 `F5` 或暂停菜单 `S & L` 手动同步重新载入.
- 校验和分歧: 不再直接踢人, 先冻结并由房主下发快照做原位修复.
- 房主退出: 正常退出联机时立即关闭服务器房间.

## 安装模组

1. 关闭游戏.
2. 取出 `Publish/client/sts2relay`, 整个目录复制到:

```text
<游戏目录>/mods/sts2relay
```

Linux 服务端从 GitHub Actions 的 `StS2Relay-linux-server` 产物获取.

3. 启动游戏, 在主菜单右下角点击“联机优化设置”.
4. 勾选“开启联机优化”, 选择通道. 中继模式填写服务器公网 IP/域名与端口, 先点“测试连接”, 确认 TCP 与 UDP 都成功后保存.
5. 重启游戏, 使 Steam 初始化兼容和网络显示名补丁完整生效. 装了 BaseLib 时, 主菜单的模组设置里也会有同一页.

## 2.4.15

- 修复战斗结束战利品阶段客机掉线重连时, 旧地图界面残留订阅导致接回失败并显示“内部错误”的问题.

## 2.4.14

- 全面重构 SL 检查点, 双阶段载入屏障, 旧同步器清理与消息缓冲保护, 解决 SL 串房间, 光标与意图节点异常及投票/确认卡死问题.
- 修复可靠 UDP 纯 ACK 风暴, 服务端回落 TCP 重复重传, 大体积重连帧传输, 房间鉴权与宽限期超时解冻及 Gateway 大包限速死锁等全链路稳健性问题.

## 2.4.13

- 修复 SL 回到游戏开局而不是当前房间开局, 以及重载后持续刷新光标报错的问题.

## 2.4.12

- 修复客机 `cut` 后可靠跳无法匹配节点, 以及显示已重连但主机攻击和击杀到不了客机的问题.

## 2.4.11

- 非战斗房间掉线后全队自动回退到房间检查点; 战斗仍可继续. 支持手动 SL 协商与暂停菜单入口.
- 修复多次瞬断后可靠跳无法匹配节点, 重连明显变慢的问题.

## 2.4.10

- 修复客机在 `?` 事件房经 Gateway `cut` 热重连后, 事件选项无法加载的问题.

## 2.4.9

- 修复 Gateway `cut` 重连后光标无法按原版 `StateAdded` 流程恢复同步的问题.

## 2.4.8

- 关闭 Server 或 Gateway 控制台时会释放端口并退出进程.
- 修复 Gateway `cut` 重连后客机队友头像仍显示掉线, 以及主机移动鼠标导致客机持续报错的问题.

## 2.4.7

- 修复 Gateway 模拟掉线恢复后客机控制台持续刷光标同步报错的问题.

## 2.4.6

- 修复客机战中重连完成战斗回放后重复抽牌的问题.

## 2.4.5

- 修复客机经 Gateway 转发时 UDP 探测失败, 只能回落 TCP 的问题.
- 修复主机与客机直连本地服务端时, 客机关闭再加入战中对局无法取得战斗回放的问题.

## 2.4.4

- 修复本机或 Windows 双栈环境下主机创建中继房间时 UDP 套接字连接失败的问题.
- 主机启动失败时显示真实网络错误, 不再误报“内部错误”.

## 2.4.3

- 修复战中重连后房主玩家列表重复及出牌阶段重连后房主不解冻的问题.
- 修复客机崩溃重启后在非战斗房间与战斗房间重连的完整流程, 同步动作/钩子/校验和/选择/奖励游标并按 4 倍速回放恢复战斗.
- 修复原位自愈中的多同名怪物匹配, 重复能力, 手牌 UI 刷新及动作后校验和比对回滚问题.
- 修复中继服务端暂停恢复 `resume` 事件, 关房通知, TCP 回落防抖, 以及 `Gateway` 的 `loss` 模拟重传停顿与 `cut` 瞬断命令.

## 2.4.2

- 客机崩溃重启后, 已开始的房间会继续出现在加入列表, 原槽位可以重新进入.
- 加入页不再把过期重连票据显示成第二个房间. 测试连接只统计当前能看见的房间.
- 新增 `Gateway` 控制台. 客机改连网关后, 可以手动模拟丢包, 断线, 限速, 高延迟和乱序.
- 结束回合重试只跟踪本地玩家自己发出的请求. 动作一旦执行或取消, 不再重试.

## 2.4.0

- 按 Plan 2.0 完成四通道原生传输, 中继逻辑帧, 战中席位保留, 重连与校验和原位自愈.
- 适配游戏 `v0.115.0`. 本机对照游戏目录里的 `sts2.dll` 编译, 最低游戏版本为 `0.115.0`.
- 断线冻结等待默认 5 分钟. 战中席位保留同样最多等待 5 分钟, 超时后按原版逻辑移除断线玩家.
- 结束回合重试只在同一回合的出牌阶段, 且本地玩家尚未结束回合时进行. 取消结束回合会立刻作废这次重试.

## 2.3.0

- 适配游戏 `v0.115.0`. 本机对照游戏目录里的 `sts2.dll` 编译, 最低游戏版本为 `0.115.0`.

## 2.2.0

- BaseLib 和 RitsuLib 都不是依赖. 没装也能用自己的设置页.
- 装了 BaseLib 时, 设置会同时挂进它的模组配置, 和主菜单按钮改的是同一份数据. RitsuLib 若在, 会镜像这一页.

## 1.1.0 修复

- 配置入口在主菜单右下角.
- 支持在地址栏直接填写 `IP:端口`, 并新增 TCP/UDP 分项连接测试.
- 修复房主大厅首帧显示 `Test Host` 的竞态.
- 修复房主停止, 切换模式后旧中转运行时残留, 导致服务器公布幽灵房间和客户端连接超时的问题.
- 旧 Steam 多人存档会先把 Steam ID 解析成用户昵称, 再按昵称接替槽位; 同名冲突会弹窗阻止误接管, 界面不显示 ID 数字串.

开启后, 多人联机的“加入”页面不再显示 Steam 好友, 而显示同一中转服务器上的可加入房间. 房主创建房间, 加入玩家, 房间等待页和局内界面仍由游戏原版负责.

## 本机双开测试

Windows 下可直接运行 `Scripts/Start_Live.bat`. 它会先停掉旧的 Origin 双开进程, 再按 Server, Gateway, Host, Client 逐一打开独立窗口. 四个终端标题分别是 `Server`, `Gateway`, `Host`, `Client`. 两个游戏窗口标题分别带 `[Host]` 和 `[Client]`. 主机连 `127.0.0.1:39000`, 客机经网关连 `127.0.0.1:39010`.

本机自动化联调运行:

```powershell
dotnet build StS2Relay.sln -c Release
dotnet run --project Test/StS2Relay.LiveTests/StS2Relay.LiveTests.csproj -c Release
```

用例范围见根目录 `Tester.md`. 套件会自己拉起 Server, Gateway, Host, Client, 经 Gateway 注入 `cut` / `down` / `up`, 并在需要时杀掉再启动客机.

也可以继续单独运行:

1. `Start_Server.bat`
2. `Start_Gateway.bat`
3. `Start_Host.bat`
4. `Start_Client.bat`

它们会准备 `Build/origin-live` 下的 Origin Debug 双开环境. 主机和客机使用隔离存档. 启动后对应终端会持续显示该进程日志. 启动前需要已经有 Origin Debug 的 `sts2.dll`, 以及 `Publish` 里的客户端模组, 服务端和网关产物.

网关窗口里可输入 `loss`, `delay`, `jitter`, `rate`, `reorder`, `cut`, `down`, `up`, `reset`. 如果只开服务端、不开网关, 客机会直连 `39000`.

## 启动服务器

### Windows

1. 将 `Publish/server/windows-x64` 整个目录上传到服务器.
2. 运行 `StS2Relay.Server.exe`.
3. 第一次启动会询问对外开放端口, 并写入同目录的 `relay-config.json`.
4. 云服务器控制台还需要放行同一端口的 TCP 和 UDP.

服务器默认建议端口为 `39000`. TCP 与 UDP 使用同一个数字端口.

### Linux

```bash
chmod +x StS2Relay.Server
./StS2Relay.Server
```

第一次启动时输入端口, 配置会保存到 `relay-config.json`. 需同时在防火墙放行该端口的 TCP 与 UDP.

也可以用参数直接启动:

```bash
./StS2Relay.Server --port 39000 --config ./relay-config.json
```

## 联机规则

- 所有玩家必须在配置里填写完全相同的服务器地址和端口.
- 只有同一服务器房间目录中的房间会显示在加入页面.
- 房主不需要公网 IP; 服务器必须允许房主和玩家主动访问.
- 同一房间的玩家必须使用相同游戏版本和相同模组版本.
- 游戏冷启动阶段仍需先进入可加载 MOD 的 Steam/兼容层环境; 模组加载后, 联机本身不检查 Steam 好友关系或联机所有权.
- 服务器地址栏可以直接填写 `IP:端口`, 程序会自动拆分; 端口输入框会作为未填写端口时的默认值.
- 读取旧 Steam 多人存档时, 房主槽位会迁移到中转房主 ID. 其他玩家优先按 Steam ID 找回槽位, 其次按昵称接替; 多个同名槽位会弹窗并拒绝自动接管.
- 服务器重启会清空当前房间. 玩家需要重新创建房间.
- 短暂断网时, 服务器宽限时间默认为 5 分钟. 超过宽限时间后, 房主端会执行原版的断线玩家移除逻辑. 已有 `relay-config.json` 会继续使用文件里的 `GraceSeconds`, 需要改成 `300` 才会生效.

## 连接失败排查

- 在配置页点击“测试连接”. TCP 成功, UDP 失败通常表示只放行了 TCP, 或者云安全组只放行了 TCP.
- TCP 直接拒绝连接通常表示服务器程序没有运行, 端口填错, 或服务器只监听了另一个端口.
- TCP/UDP 都超时通常表示公网 IP 填错, 服务器路由不通, 或安全组完全未放行.
- 服务器地址既可以在 IP 栏填写纯 IP, 也可以直接粘贴 `IP:端口`; 后者会自动拆出端口.
- 更新 `1.1.0` 时必须同时替换客户端 DLL 和服务器程序, 否则服务器不会提供新的 UDP 探针与存档槽位数据.

## 发布包内容

```text
Publish/client/sts2relay/
  sts2relay.json
  sts2relay.dll
Publish/server/
  windows-x64/StS2Relay.Server.exe
  linux-x64/StS2Relay.Server
Publish/gateway/
  windows-x64/StS2Relay.Gateway.exe
  linux-x64/StS2Relay.Gateway
```

本仓库和发布包不包含游戏程序集, 游戏资源, Steamworks 运行库或 Steam 登录凭据.

## 构建

本机编译 Windows 模组和 Windows 服务端. Linux 服务端只在 GitHub Actions 上编译.

工具链与官方一致: .NET 9, Godot.NET.Sdk `4.5.1`, 语言版本 `13.0`. 客户端引用本机游戏目录中的 `sts2.dll`, `0Harmony.dll`, `GodotSharp.dll`, `Steamworks.NET.dll`.

在仓库根目录执行:

```text
dotnet build StS2Relay.sln -c Release
dotnet test StS2Relay.sln -c Release --no-build
dotnet run --project Test/StS2Relay.PatchProbe -c Release --no-build
dotnet run --project Test/StS2Relay.Smoke -c Release --no-build
```

目录约定:

- `Packages/`: NuGet 下载的库
- `Build/`: 编译中间产物
- `Publish/`: 编译结果
- Git 只追踪 `Src`, `Res`, `Test`, `Docs`, `Scripts`

解决方案包含这些项目:

- `StS2Relay.Client`, 命名空间 `StS2Relay.Client`, 输出 `sts2relay.dll`
- `StS2Relay.Server`, 命名空间 `StS2Relay.Server`
- `StS2Relay.Common`, 命名空间 `StS2Relay.Common`, 客户端与服务端共用的线路协议
- `StS2Relay.Tests`, 协议单元测试
- `StS2Relay.PatchProbe`, 对照本机游戏程序集检查 Harmony 目标
- `StS2Relay.Smoke`, 本机服务端异构混连冒烟

产物不携带游戏程序集, BaseLib 或 RitsuLib.
