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
检查顺序仍受调度和对端触发影响。未强制两端的两族都在提名前成功，未隔离 prflx、真实公网或移动网络，不能推断成功率。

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
