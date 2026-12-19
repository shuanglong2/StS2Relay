# Changelog

## 2.4.0

- 按 Plan 2.0 完成 Steam, 局域网, 直连 IP, 中继服务器四通道原生传输.
- 中继按节点独立探测 UDP, 失败留在 TCP, 运行中 UDP 中断回落到 TCP.
- 战中客机掉线时房主保留席位并冻结等待. 客机可原位接回, 崩溃重启后按战斗回放追帧.
- 校验和分歧不再直接踢人, 先冻结并由房主下发快照做原位修复.
- 断线冻结等待默认 5 分钟. 已有 `relay-config.json` 需要把 `GraceSeconds` 改成 `300` 才会生效.
- 结束回合重试只作用于同一回合的出牌阶段, 取消结束回合会立刻作废重试.
- 增加 `Scripts/Start_Server.bat`, `Start_Host.bat`, `Start_Client.bat`, 用于 Origin Debug 本机双开测试.
