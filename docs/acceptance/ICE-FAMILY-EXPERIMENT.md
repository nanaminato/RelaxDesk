# ICE 双端排序实验

Windows x64、MSVC 19.51、libjuice 9924b454794e00237192c799b7d07d9c7b00af2e。
运行 `./scripts/test-ice-preference.ps1`。脚本从锁定提交导出两份独立源码，只在测试副本记录检查族。
两端使用真实 agent、独立双栈 UDP socket、测试专用环回候选，完成提名后互发 8 字节标记。
role 为 controlling 端编号，order 表示反转输入，drop 用无响应端口模拟，refresh 通过增量 API 补入第二族。
A/B 依次为候选对顺序（+ 表示采样时已成功）、发出的检查族序列、实际提名族。ms 从交换描述到两端完成。

第一版只改 ordered_pairs。pref=1、role=0、order=0 时 A 排列 4+6+，实际检查 644。检查调度与数组顺序分离，
且数组顺序不再符合原 pair priority。弃用比较器，改为仅在计算本地优先级时对调 IPv4 和 IPv6 的基值，包含合成对与角色切换。
保留上游提名时钟和对端声明值。补丁 DEFAULT 与上游四次均选择 IPv6，软偏好完整描述 8/8 选中首选族，
首选端口无响应 8/8 在 3 秒内选中另一族。补收可能晚于提名，未要求强制迁移。
检查顺序仍受调度和对端触发影响。首轮未控制双方的两族完成时序。下文补充了双族竞争和 prflx 实验，未验证真实公网或移动网络，不能推断成功率。

## 上游

```text
pref=0 role=0 order=0 drop=0 refresh=0 ms=125 A=6+4-/66/6 B=6+4+/46/6 media=1
pref=0 role=0 order=1 drop=0 refresh=0 ms=125 A=6+4-/66/6 B=6+4+/46/6 media=1
pref=0 role=1 order=0 drop=0 refresh=0 ms=125 A=6+4+/64/6 B=6+4+/466/6 media=1
pref=0 role=1 order=1 drop=0 refresh=0 ms=125 A=6+4+/64/6 B=6+4+/466/6 media=1
```

## 已弃用的比较器

```text
pref=0 role=0 order=0 drop=0 refresh=0 ms=125 A=6+4-/66/6 B=6+4+/46/6 media=1
pref=1 role=0 order=0 drop=0 refresh=0 ms=78 A=4+6+/644/4 B=4+6-/4/4 media=1
pref=1 role=0 order=0 drop=4 refresh=0 ms=2016 A=4-6+/64446/6 B=4-6+/4644/6 media=1
pref=1 role=0 order=0 drop=0 refresh=1 ms=78 A=4+6+/464/4 B=4+6-/4/4 media=1
pref=2 role=0 order=0 drop=0 refresh=0 ms=125 A=6+4-/66/6 B=6+4+/46/6 media=1
pref=2 role=0 order=0 drop=6 refresh=0 ms=2094 A=6-4+/64664/4 B=6-4+/6466/4 media=1
pref=2 role=0 order=0 drop=0 refresh=1 ms=125 A=6+4+/466/6 B=6+4+/46/6 media=1
pref=0 role=0 order=1 drop=0 refresh=0 ms=16 A=6+4-/66/6 B=6+4-/6/6 media=1
pref=1 role=0 order=1 drop=0 refresh=0 ms=78 A=4+6+/644/4 B=4+6-/4/4 media=1
pref=1 role=0 order=1 drop=4 refresh=0 ms=2016 A=4-6+/64446/6 B=4-6+/4644/6 media=1
pref=1 role=0 order=1 drop=0 refresh=1 ms=78 A=4+6+/644/4 B=4+6-/4/4 media=1
pref=2 role=0 order=1 drop=0 refresh=0 ms=125 A=6+4-/66/6 B=6+4+/46/6 media=1
pref=2 role=0 order=1 drop=6 refresh=0 ms=2094 A=6-4+/64664/4 B=6-4+/6466/4 media=1
pref=2 role=0 order=1 drop=0 refresh=1 ms=78 A=6+4+/646/6 B=6+4-/6/6 media=1
pref=0 role=1 order=0 drop=0 refresh=0 ms=125 A=6+4+/64/6 B=6+4+/466/6 media=1
pref=1 role=1 order=0 drop=0 refresh=0 ms=78 A=4+6+/64/4 B=4+6-/44/4 media=1
pref=1 role=1 order=0 drop=4 refresh=0 ms=2140 A=4-6+/6444/6 B=4-6+/46446/6 media=1
pref=1 role=1 order=0 drop=0 refresh=1 ms=78 A=4+6+/46/4 B=4+6-4+/444/4 media=1
pref=2 role=1 order=0 drop=0 refresh=0 ms=125 A=6+4+/64/6 B=6+4+/466/6 media=1
pref=2 role=1 order=0 drop=6 refresh=0 ms=2094 A=6-4+/6466/4 B=6-4+/64664/4 media=1
pref=2 role=1 order=0 drop=0 refresh=1 ms=15 A=6+4+/46/4 B=6-4+6-/44/4 media=1
pref=0 role=1 order=1 drop=0 refresh=0 ms=125 A=6+4+/64/6 B=6+4+/466/6 media=1
pref=1 role=1 order=1 drop=0 refresh=0 ms=140 A=4+6+/64/4 B=4+6+6+/6644/4 media=1
pref=1 role=1 order=1 drop=4 refresh=0 ms=2031 A=4-6+/6444/6 B=4-6+/64446/6 media=1
pref=1 role=1 order=1 drop=0 refresh=1 ms=78 A=4+6+/64/4 B=4+6+/644/4 media=1
pref=2 role=1 order=1 drop=0 refresh=0 ms=125 A=6+4+/64/6 B=6+4+/466/6 media=1
pref=2 role=1 order=1 drop=6 refresh=0 ms=2078 A=6-4+/6466/4 B=6-4+/64664/4 media=1
pref=2 role=1 order=1 drop=0 refresh=1 ms=79 A=6+4+/64/6 B=6+4-/66/6 media=1
```

## 本地优先级

```text
pref=0 role=0 order=0 drop=0 refresh=0 ms=125 A=6+4-/66/6 B=6+4+/46/6 media=1
pref=1 role=0 order=0 drop=0 refresh=0 ms=125 A=4+6-/44/4 B=4+6+/64/4 media=1
pref=1 role=0 order=0 drop=4 refresh=0 ms=2094 A=4-6+/46446/6 B=4-6+/4644/6 media=1
pref=1 role=0 order=0 drop=0 refresh=1 ms=78 A=4+6+/464/4 B=4+6-/4/4 media=1
pref=2 role=0 order=0 drop=0 refresh=0 ms=125 A=6+4-/66/6 B=6+4+/46/6 media=1
pref=2 role=0 order=0 drop=6 refresh=0 ms=2094 A=6-4+/64664/4 B=6-4+/6466/4 media=1
pref=2 role=0 order=0 drop=0 refresh=1 ms=125 A=6+4+/466/6 B=6+4+/46/6 media=1
pref=0 role=0 order=1 drop=0 refresh=0 ms=125 A=6+4-/66/6 B=6+4+/46/6 media=1
pref=1 role=0 order=1 drop=0 refresh=0 ms=125 A=4+6-/44/4 B=4+6+/64/4 media=1
pref=1 role=0 order=1 drop=4 refresh=0 ms=2094 A=4-6+/46446/6 B=4-6+/4644/6 media=1
pref=1 role=0 order=1 drop=0 refresh=1 ms=125 A=4+6+/644/4 B=4+6+/64/4 media=1
pref=2 role=0 order=1 drop=0 refresh=0 ms=125 A=6+4-/66/6 B=6+4+/46/6 media=1
pref=2 role=0 order=1 drop=6 refresh=0 ms=2094 A=6-4+/64664/4 B=6-4+/6466/4 media=1
pref=2 role=0 order=1 drop=0 refresh=1 ms=0 A=6+4+/646/6 B=6+4+4-/64/6 media=1
pref=0 role=1 order=0 drop=0 refresh=0 ms=125 A=6+4+/64/6 B=6+4+/466/6 media=1
pref=1 role=1 order=0 drop=0 refresh=0 ms=125 A=4+6+/46/4 B=4+6+/644/4 media=1
pref=1 role=1 order=0 drop=4 refresh=0 ms=2094 A=4-6+/4644/6 B=4-6+/46446/6 media=1
pref=1 role=1 order=0 drop=0 refresh=1 ms=78 A=4+6+/46/4 B=4+6-/44/4 media=1
pref=2 role=1 order=0 drop=0 refresh=0 ms=125 A=6+4+/64/6 B=6+4+/466/6 media=1
pref=2 role=1 order=0 drop=6 refresh=0 ms=2093 A=6-4+/6466/4 B=6-4+/64664/4 media=1
pref=2 role=1 order=0 drop=0 refresh=1 ms=125 A=6+4+/46/6 B=6+4+/466/6 media=1
pref=0 role=1 order=1 drop=0 refresh=0 ms=125 A=6+4+/64/6 B=6+4+/466/6 media=1
pref=1 role=1 order=1 drop=0 refresh=0 ms=125 A=4+6+/46/4 B=4+6+/644/4 media=1
pref=1 role=1 order=1 drop=4 refresh=0 ms=2094 A=4-6+/4644/6 B=4-6+/46446/6 media=1
pref=1 role=1 order=1 drop=0 refresh=1 ms=125 A=4+6+/64/4 B=4+6+/644/4 media=1
pref=2 role=1 order=1 drop=0 refresh=0 ms=125 A=6+4+/64/6 B=6+4+/466/6 media=1
pref=2 role=1 order=1 drop=6 refresh=0 ms=2094 A=6-4+/6466/4 B=6-4+/64664/4 media=1
pref=2 role=1 order=1 drop=0 refresh=1 ms=16 A=6+4-/6/6 B=6+4-/66/6 media=1
```

## 双端竞争、入站检查与角色切换

2026-12-28 在同一 Windows x64 环境用上述脚本复跑。原有上游 4 组和补丁 36 组也通过。

- dual 使用两只真实 agent 和一个仅绑定回环的 UDP 转发器。非首选族直通，转发器先丢弃部分首选族请求，等两端的非首选族都已成功，再依次放行被控端与控制端的首选族检查。只控制数据报到达顺序，保留原生重传和提名计时。首次收到带 USE-CANDIDATE 的请求、尚未转给对端时检查双方四个 pair 都为 SUCCEEDED。交换控制角色、反转输入后，8/8 均在 3 秒内选中首选族并双向收到媒体标记。deferred 统计测试侧丢弃的请求，时间包含等待重传。
- inbound 只给一侧提供对端候选，两端初始均为 controlling。允许对应族时，另一侧从带 ICE 凭据的入站检查学习 prflx，按 tiebreaker 切换角色，验证所选远端类型、保留的优先级和双向媒体。禁止对应族时，测试副本在过滤前计到两次入站检查，未学习地址、未建对、未触发出站检查，发送返回失败。这里计数来自测试副本内部，不代替真机外部抓包。
- synthetic 在未收集、无远端凭据的 agent 中用缺少 local 的候选对检查地址分类和两种角色下的精确优先级，独立按 8191/4095 和候选对公式核算。覆盖 IPv4、IPv4-mapped、ULA 与 NAT64 合成地址，使用只取远端的 API 核对结果，并验证建对后 Setter 不可修改。未在 NAT64 网络中拨号。

```text
synthetic=0 pairs=4 priorities=ok local=absent remote=ok roles=2
synthetic=1 pairs=4 priorities=ok local=absent remote=ok roles=2
synthetic=2 pairs=4 priorities=ok local=absent remote=ok roles=2
synthetic=3 pairs=2 priorities=ok local=absent remote=ok roles=2
synthetic=4 pairs=2 priorities=ok local=absent remote=ok roles=2
inbound=4 forbidden=1 received=2 learned=0 role_switched=0 media=0
inbound=4 forbidden=0 received=4 learned=1 role_switched=1 media=1
dual=4 controller=0 order=0 deferred=3 both_succeeded=1 nominated=4 media=1 ms=657
dual=4 controller=0 order=1 deferred=3 both_succeeded=1 nominated=4 media=1 ms=672
dual=4 controller=1 order=0 deferred=3 both_succeeded=1 nominated=4 media=1 ms=672
dual=4 controller=1 order=1 deferred=3 both_succeeded=1 nominated=4 media=1 ms=672
inbound=6 forbidden=1 received=2 learned=0 role_switched=0 media=0
inbound=6 forbidden=0 received=4 learned=1 role_switched=1 media=1
dual=6 controller=0 order=0 deferred=3 both_succeeded=1 nominated=6 media=1 ms=656
dual=6 controller=0 order=1 deferred=3 both_succeeded=1 nominated=6 media=1 ms=640
dual=6 controller=1 order=0 deferred=3 both_succeeded=1 nominated=6 media=1 ms=687
dual=6 controller=1 order=1 deferred=3 both_succeeded=1 nominated=6 media=1 ms=672
```
