# 用 Docker 部署 RelaxDesk 中转服务器

`RelaxDesk.Rendezvous` 将设备目录、P2P 信令、WSS 中转和可选的 Web 管理后台打在同一镜像中。Host 和 Viewer 向服务器发起出站连接。只使用设备 ID 和中转时，Host 无需将 `48200` 端口映射到公网。

## 1. 从 GHCR 拉取镜像

公开镜像支持 **Linux AMD64 和 ARM64**。两种架构共用一个标签，Docker 按服务器架构自动选择。部署机需要 Docker Engine 和 Docker Compose v2 或更高版本，无需登录 GitHub 或另装 .NET、Node.js。

```bash
image=ghcr.io/nanaminato/relaxdesk-relay:latest
docker pull "$image"
docker version --format '{{.Server.Os}}/{{.Server.Arch}}'
docker image inspect "$image" --format '{{.Os}}/{{.Architecture}} {{.Config.User}} {{index .Config.Labels "org.opencontainers.image.revision"}}'
```

检查 Docker 服务端和镜像的架构是否一致。镜像以 `app` 用户运行，最后一列是源码提交号。Compose 模板不固定 `platform`，两种架构使用同一配置。

| Linux 主机 | Docker 平台 | .NET 发布目标 |
| --- | --- | --- |
| x86_64（Intel / AMD） | `linux/amd64` | `linux-x64` |
| aarch64（64 位 ARM） | `linux/arm64` | `linux-arm64` |

### 固定版本和检查架构

首次体验可用 `latest`。生产部署建议固定**多架构索引摘要**。在装有 Docker Buildx 的机器上运行下面的命令，确认输出中有两个平台。脚本从顶部 `Digest` 提取索引摘要。各平台条目下的摘要只对应单个平台。

```bash
repo=ghcr.io/nanaminato/relaxdesk-relay
index=$(docker buildx imagetools inspect "$repo:latest")
printf '%s\n' "$index"
digest=$(printf '%s\n' "$index" | awk '/^Digest:/ {print $2}')
if [[ "$digest" =~ ^sha256:[0-9a-f]{64}$ ]]; then
  docker pull "$repo@$digest" && printf 'RELAY_IMAGE=%s@%s\n' "$repo" "$digest"
fi
```

将输出的 `RELAY_IMAGE=…` 一行填入第二步的 `.env`。这样两种主机都能固定同一版本，同时各自使用原生镜像。

| 引用 | 什么时候更新 |
| --- | --- |
| `latest` | `main` 分支上影响 Relay 的改动通过构建和拉取验证后更新 |
| `sha-<40 位 Git 提交号>` | 两个架构通过全部发布前测试后创建，供原生运行器匿名拉取验证 |
| `v<版本号>` | 推送对应 Git 版本标签后生成，与 Git 标签同名。旧版本不会自动补发，早期标签可能只有 AMD64 |

[镜像版本](https://github.com/nanaminato/RelaxDesk/pkgs/container/relaxdesk-relay) · [发布工作流](https://github.com/nanaminato/RelaxDesk/actions/workflows/relay-ghcr.yml) · [离线部署和本地构建](#离线部署和本地构建)

## 2. 准备 Compose 和证书

在独立目录中放置 [compose.yaml](../../packaging/relay/compose.yaml) 和 [relay.env.example](../../packaging/relay/relay.env.example)。没有源码时，可在新目录执行以下命令下载模板。默认从 `main` 下载。若要固定模板版本，请将 `ref` 改为包含这两个文件的 Git 提交或版本标签。

```bash
ref=main
base="https://raw.githubusercontent.com/nanaminato/RelaxDesk/$ref/packaging/relay"
curl -fsSLo compose.yaml "$base/compose.yaml"
curl -fsSLo relay.env.example "$base/relay.env.example"
```

首次部署时复制配置样例，已有配置请保留。Compose 只使用已经拉取、导入或自行构建的镜像，重启不会自动切换版本。

```bash
umask 077
test -e .env || cp relay.env.example .env
chmod 600 .env
```

将覆盖服务域名且包含私钥的证书放在 `compose.yaml` 同目录，文件名为 `relay.pfx`。镜像以非 root 用户 `app` 运行，需授予该用户读取 PFX 的权限。只读挂载不会自动赋予文件读取权限。将 `image` 设为实际镜像引用后，可用 `docker run --rm --entrypoint id "$image"` 查看镜像内的 UID 和 GID。

用编辑器填写 `.env`。不要把证书、密码或填写后的配置提交到仓库。包含 `$` 或 `#` 的密码可用单引号包裹。示例通过环境变量把密码传给 Kestrel，能查看容器配置的用户也可能读到它。排障时使用 `docker compose config --quiet`，避免输出完整配置。

| 变量 | 填写方式 |
| --- | --- |
| `RELAY_IMAGE` | 默认 `ghcr.io/nanaminato/relaxdesk-relay:latest`。可改为完整摘要引用、已发布的版本标签或自行构建的本地标签 |
| `RELAY_PFX_PASSWORD` | 必填，与 `relay.pfx` 匹配 |
| `RELAY_BIND` | 默认 `127.0.0.1`，仅供服务器本机或本机代理连接。需要客户端直连时改为服务器可达的网卡 IPv4 地址 |
| `RELAY_PORT` | 宿主机 TCP 端口，默认 `8443`，映射到容器 `8443` |
| `RELAY_VOLUME` | 外部命名卷，默认 `relaxdesk-relay-data`。已有部署应填写原数据卷名称 |
| `RELAY_ACCESS_MODE` | 示例使用 `Private`，控制端须先获授权。程序缺省为 `Mixed`，未授权的 Viewer 只可尝试 P2P。管理后台保存的策略优先于环境变量 |

## 3. 启动与检查

首次部署创建数据卷。下例使用默认卷名。迁移旧实例时先确认旧卷名称、备份数据并停止旧容器，避免两台服务同时写入同一 SQLite 库。

```bash
docker volume create relaxdesk-relay-data
docker compose config --quiet && docker compose up -d
docker compose ps
docker compose logs --tail 50 relay
```

容器启动后，先在服务器本机检查。替换下面的域名，使其匹配证书。`--resolve` 仅用于本机回环测试，仍会验证域名和证书链。若已绑定到指定网卡，请把 `127.0.0.1` 改成该地址。私有 CA 证书可给 curl 添加 `--cacert /path/to/ca.pem`。

```bash
domain=relay.example.com
port=8443
curl -fsS --resolve "$domain:$port:127.0.0.1" "https://$domain:$port/healthz"
curl -fsS --resolve "$domain:$port:127.0.0.1" "https://$domain:$port/v1/directory"
```

健康接口应返回 `{"status":"ok"}`，目录接口返回 `serverId`。保存这台服务器的 UUID，客户端首次添加和升级复测时都要核对。管理后台默认关闭。

**让其他设备连接**时，选择以下一种方式。

- **直接访问**。将 `RELAY_BIND` 改成客户端可达的服务器接口地址，重新执行 `docker compose up -d`。配置域名解析、网络入口和防火墙，仅放行所需来源至业务 TCP 端口。客户端填写 `https://relay.example.com:8443`。
- **同机反向代理**。保留回环绑定，让代理以 HTTPS 回源，验证上游证书并支持 WebSocket 升级和长期连接。客户端填写代理对外的 HTTPS 地址。服务拒绝明文 HTTP 回源。管理入口的独立配置见[管理后台](../design/RELAY-VIEWER-ACCESS.md#启用管理后台)。

在另一台设备访问同一个 `/healthz`，确认域名、端口和证书均正确。随后用实际会话验证 WSS。

### 可选实验 · QUIC 视频中转

基础 Compose 只发布 TCP。实验需从包含本次改动的源码构建镜像，配套更新 Host、Viewer 和原生库。下方历史验收表不覆盖 UDP。仅在隔离测试网络使用，先读[端口复用实验和待验项](../acceptance/RELAY-QUIC-AND-ICE.md)。

将 [compose.udp.yaml](../../packaging/relay/compose.udp.yaml) 也复制到部署目录。按上文准备证书、私有配置和卷，确认没有正在使用的会话。切换配置会重建容器并中断现有会话。

```bash
docker compose -f compose.yaml -f compose.udp.yaml config --quiet
docker compose -f compose.yaml -f compose.udp.yaml up -d
docker compose -f compose.yaml -f compose.udp.yaml port --protocol udp relay 48201
```

- 示例把容器的 `48201/udp` 映射至宿主机回环。跨机测试将 `RELAY_UDP_BIND` 改为指定网卡地址，IPv6 用方括号包裹。只对测试来源放行防火墙及安全组的 UDP 端口。保留原 HTTPS/WSS TCP 端口。
- `RELAY_UDP_LISTEN` 是容器内逗号分隔的 IP 列表。默认 `0.0.0.0` 在启动时展开为各 IPv4 单播地址。启用 IPv6 需有可路由的容器网络并按需加上 `::`。地址变更后重启。宿主机端口为 `RELAY_UDP_PORT`，对客户端公布网关外侧的 `RELAY_UDP_ADVERTISED_PORT`，两者默认均为 48201。
- 直接启动服务时，显式设置 `Relay__Udp__Enabled=true`、`Relay__Udp__Listen`、`Relay__Udp__Port`、`Relay__Udp__AdvertisedPort`。默认禁用。开关仅在启动时读取。
- UDP 使用胜出 WSS 地址的主机名，每轮固定一个解析地址。每个公布的地址都要让 UDP、WSS 和 HTTPS 到达同一持有会话的 Relay 进程。普通 HTTP 反代无法转发该 UDP 端口。多实例随机分配、代理改变回包源地址或只有部分 A/AAAA 记录可达均可能使升级失败。
- 多个客户端共用出口或反代时需留意 HTTP 429。目录服务按连接来源地址散列分桶，每秒每桶 64 个请求，全局 256 个。WSS 升级、领票、确认和撤销都占用请求额度。集中启动或重连时分批测试，分别观察 Control 建连和视频升级是否成功。
- 反代保留 Control 升级响应的 `X-RelaxDesk-Media-Grant`，对同源 `/v1/relay/media/{ticket,confirm,revoke}` POST 透传 `Authorization: Bearer`，不重定向、不缓存。禁记凭据、报文、原始端点和配对标识。去掉升级响应头应保留 WSS 视频。
- 核对连接详情中的控制和视频路径。视频应先经 WSS，再按策略升级。QUIC 中转不属于 P2P。用 `RelaxDesk.Relay.Udp` 的 `relaxdesk.relay.udp.events`、`forwarded_bytes` 和 `bindings` 检查结果、转发字节和活动对数。WSS 和 UDP 视频共享额度，另有限制每秒包数、账户与全局用量的配置，见 [RelayUdpService](../../src/RelaxDesk.Rendezvous/RelayUdpService.cs)。

端点登记只能证明注册时可达，无法逐包认证来源。伪造或复用已登记的公网端点可能消耗出口和会话额度，迟到密文可能误转发。撤销丢失时，已生效的对可持续至下一次更高代次注册或 Control 销毁。要求转发前认证或严格隔离公网端点代次时请保留默认配置。退出实验用 `docker compose -f compose.yaml up -d` 重建并撤回 UDP 放行，检查只剩 TCP 映射。

## 4. 授权并连接

1. 在 Host 的「设置 → 服务器设置」选择「使用自建服务器」，填写 HTTPS 地址并保存。核对服务器 UUID，开始共享后记下九位设备 ID。
2. 在服务器部署目录执行下列命令，得到一次性邀请码。有效期为 30 分钟，只可成功兑换一次。通过可信渠道交给目标 Viewer。

   ```bash
   docker compose exec -T relay dotnet RelaxDesk.Rendezvous.dll --issue-viewer-invite
   ```

3. Windows Viewer 打开「设置 → 管理服务器」，Android 打开「设置 → Relay 服务器」。添加同一服务器，核对证书和 UUID，用邀请码激活本机。
4. 在 Viewer 选择「按 ID 查询」，输入 Host 的九位编号。核对 Host 的 TLS 指纹，使用 Host 登录信息连接并按策略完成批准。中转服务器授权和 Host 访问授权分开管理。
5. 验证中转时选择仅 Relay 路径，在连接信息中确认实际路径、画面和输入。自动模式可能优先直连。

查询授权使用 `docker compose exec -T relay dotnet RelaxDesk.Rendezvous.dll --list-viewers`。撤销、管理后台和四种访问模式详见[控制端准入](../design/RELAY-VIEWER-ACCESS.md)。

## 5. 备份、升级和恢复

`/data/rendezvous.db` 与同目录的 SQLite 辅助文件一起保存在命名卷中。数据卷包含服务器 UUID、设备登记、授权与撤销信息。只保存 Docker 镜像无法恢复这些数据。

升级会中断现有中转连接。先记录当前镜像的摘要和版本，保存旧配置，再拉取目标版本。用相同的 `latest` 标签更新时也要先执行 `docker pull`。离线部署则导入新归档。

```bash
current=$(docker inspect "$(docker compose ps -q relay)" --format '{{.Image}}')
docker image inspect "$current" --format '{{json .RepoDigests}}'
docker image tag "$current" "relaxdesk-relay:rollback-$(date +%Y%m%d-%H%M%S)"
docker pull ghcr.io/nanaminato/relaxdesk-relay:latest
```

在维护窗口停止服务，再备份整个数据目录。

```bash
set -e
umask 077
backup="backup-$(date +%Y%m%d-%H%M%S)"
mkdir "$backup"
docker compose stop relay
docker cp "$(docker compose ps -aq relay):/data/." "$backup/"
test -s "$backup/rendezvous.db"
```

保留原镜像标签和原配置。更新 `.env` 中的 `RELAY_IMAGE`，保留原 `RELAY_VOLUME`，执行 `docker compose up -d --force-recreate`。更换 PFX 或密码时也要重建容器。检查健康状态、服务器 UUID、Host 原设备 ID 和已授权 Viewer 的连接。如果需要回退，先停止新容器，再将 `RELAY_IMAGE` 设为之前保存的完整摘要引用或本地 `rollback-` 标签。使用对应的数据备份，恢复时保持文件可由 `app` 读写。

临时停止使用 `docker compose stop`。移除容器和项目网络使用 `docker compose down`。模板使用[外部命名卷](https://docs.docker.com/reference/cli/docker/compose/down/)，请单独保管数据卷和备份。

## 离线部署和本地构建

在能访问 GHCR 的 Docker 主机上，按**离线目标机**的架构选择 `arch`。下面以 ARM64 为例，AMD64 目标机将其改为 `amd64`。[`docker image save --platform`](https://docs.docker.com/reference/cli/docker/image/save/) 需要 Docker API 1.48 或更高版本。旧版可在同架构且只有目标平台镜像的 Docker 引擎上执行普通 `docker pull` 和 `docker image save`。

```bash
arch=arm64
image=ghcr.io/nanaminato/relaxdesk-relay:latest
archive="relaxdesk-relay-$arch.tar"
docker pull --platform "linux/$arch" "$image" &&
  docker image save --platform "linux/$arch" -o "$archive" "$image" &&
  sha256sum "$archive" > "$archive.sha256"
```

把对应架构的 tar、校验文件和第二步的两个模板一起传到目标机。确认 `arch` 与导出时相同，校验并导入。检查实际加载的架构后继续[第二步](#2-准备-compose-和证书)。

```bash
arch=arm64
archive="relaxdesk-relay-$arch.tar"
sha256sum -c "$archive.sha256" &&
  docker image load -i "$archive" &&
  docker image inspect ghcr.io/nanaminato/relaxdesk-relay:latest --format '{{.Os}}/{{.Architecture}}'
```

### 直接从源码构建

构建机需要 Git、.NET SDK 11.0.100 同功能带的稳定补丁、Node.js 和 npm（[管理后台依赖](../design/RELAY-VIEWER-ACCESS.md#从源码构建管理后台)），以及可运行 Linux 容器的 Docker。发布项目会自动构建并嵌入 Angular 管理页面。无需编译 Windows 客户端。

在仓库根目录用 PowerShell 7.4 或更高版本运行，Docker 引擎须为 Linux AMD64 或 ARM64。脚本读取引擎架构并选择匹配的 .NET 发布目标，确保镜像中的 SQLite 原生库能够加载。请使用与客户端匹配的源码。下面以提交号命名镜像，也可自行选择尚未使用的标签。

```powershell
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$arch = docker version --format '{{.Server.Arch}}'
$rid = switch ($arch) {
    'amd64' { 'linux-x64' }
    'arm64' { 'linux-arm64' }
    default { throw "不支持的架构 $arch" }
}
$tag = "$(git rev-parse --short HEAD)-$arch"
$publish = "build/relay-publish-$tag"
if (Test-Path $publish) { throw '请使用新的发布目录' }
dotnet publish src/RelaxDesk.Rendezvous -c Release -r $rid --self-contained false -p:UseAppHost=false -o $publish
Copy-Item LICENSE "$publish/LICENSE"
docker build --platform "linux/$arch" -f packaging/relay/Dockerfile -t "relaxdesk-relay:$tag" $publish
docker image inspect "relaxdesk-relay:$tag" --format '{{.Os}}/{{.Architecture}} {{.Config.User}}'
```

预期输出 `linux/amd64 app` 或 `linux/arm64 app`。Dockerfile 只复制发布目录，**不要把仓库根目录用作构建上下文**。证书、数据库和部署配置均放在镜像外。构建机和部署机使用同一 Docker 引擎时可跳过导出与导入。

部署机需要使用同一版本的 Compose 模板和配置样例。跨机器部署时，将下列命令生成的 tar 和校验文件，以及 `packaging/relay/` 中的 `compose.yaml` 和 `relay.env.example` 一起传到服务器上的独立部署目录。

```powershell
$archive = "relaxdesk-relay-$tag.tar"
docker image save -o "build/$archive" "relaxdesk-relay:$tag"
$hash = (Get-FileHash "build/$archive" -Algorithm SHA256).Hash
"$hash  $archive" | Set-Content "build/$archive.sha256" -Encoding ascii
```

在目标机使用以下命令导入。把 `RELAY_IMAGE` 改成导入后显示的本地标签，再继续第二步。

```bash
# 把版本替换为实际文件名中的标签
tag='替换为版本'
sha256sum -c "relaxdesk-relay-$tag.tar.sha256" &&
  docker image load -i "relaxdesk-relay-$tag.tar"
docker image ls relaxdesk-relay
```

## 自动发布

[Relay 发布工作流](../../.github/workflows/relay-ghcr.yml)在 `main` 上的服务、共享核心、管理前端、镜像和相关压测文件变更时触发。也支持推送 `v` 开头的版本标签，或在 [Actions](https://github.com/nanaminato/RelaxDesk/actions/workflows/relay-ghcr.yml) 手动运行。无需配置个人令牌。

**AMD64 和 ARM64 都通过原生压力和稳定性测试后，工作流才会向 GHCR 推送镜像。** 测试失败或取消时，本次发布停止，已有镜像标签保持不变。

| 触发方式 | 32 会话长稳时长 | 发布行为 |
| --- | --- | --- |
| `main` 相关变更或版本标签 | 10 分钟 | 通过后发布 |
| 每周日 03:23 UTC | 60 分钟 | 只测试 |
| 手动运行 | `soak_minutes` 可选 10、60 或 120 分钟 | 默认勾选 `test_only`，仅测试。取消勾选才会进入发布流程 |

在 Actions 选择 **RelaxDesk Relay on GHCR → Run workflow**，使用 `main` 或受支持的版本标签。要单独评估容量，保留 `test_only` 勾选。仅测试时会构建并运行候选镜像，保存报告并跳过镜像归档和所有发布步骤。

### 发布流程

1. `test` 在两种原生 Linux 运行器上分别构建。先验证 HTTPS 和数据卷重建，再运行 60 秒 WSS 会话回收测试，接着依次测试 1、8、32、64、96、128 个并发会话，最后保持 32 个会话持续传输。测试任务只有仓库读取权限。发布时保存通过测试的镜像归档和 SHA-256。
2. `publish` 等待整个测试矩阵成功，再下载对应归档、验证 SHA-256、架构、用户与源码提交。发布任务使用 `GITHUB_TOKEN` 推送已经测试的镜像，不重新构建。
3. `index` 校验两个平台的摘要，生成同一提交的多架构索引。`verify` 在两台新运行器上匿名拉取该索引，确认 Docker 自动选型、源码版本、非 root 用户和 HTTPS 重建。
4. `promote` 仅在上述步骤成功后更新 `latest` 或对应的版本标签。若已有提交标签但公开版本没有更新，检查索引、拉取和最终发布步骤。

### 查看测试结果

在运行页面的 **Summary** 比较两个架构各档的有效吞吐、控制 RTT P95/P99、CPU 均值及内存峰值和变化量。先确认六档连续通过的最高档，再单独检查长稳结果。短时满档通过不代表该档可长期运行。

在 **Artifacts** 下载 `relay-performance-amd64` 或 `relay-performance-arm64`，报告保留 14 天。`relay-image-*` 仅用于传递待发布镜像，保留 1 天。

| 文件 | 用途 |
| --- | --- |
| `report.json`、`workload.log` | 核对会话回收、短时吞吐和逐轮结果 |
| `capacity.json` | 查看 `capacity_floor`、各档和长稳判定、逐窗指标、续租和资源采样 |
| `tier-*.log`、`soak.log` | 定位失败的档位、时间窗口和会话。测试中途退出时先检查最后一段日志 |

[性能门槛与复测方法](../BENCHMARKS.md#中转服务器原生并发测试)说明各项统计口径和本地运行方法。回环测试只能反映固定负载下的中转行为，不能推算公网并发容量。

## 故障排查

| 现象 | 优先检查 |
| --- | --- |
| `no matching manifest` 或 `exec format error` | 核对 Docker 服务端架构，检查标签是否包含所需平台、是否固定了单架构摘要、离线 tar 是否匹配目标机。移除不匹配的 `platform` 或 `DOCKER_DEFAULT_PLATFORM` 设置 |
| 构建完成但没有新镜像 | 先确认本次运行是否只做测试，再检查两个 `test` 任务和各自的性能报告。任一项失败时 `publish` 不会启动。若已通过，请继续检查归档校验、索引合并和匿名拉取任务 |
| 找不到镜像 | 检查 `docker image inspect` 能否找到 `RELAY_IMAGE` 指定的完整名称或摘要，并确认拉取与部署使用同一 Docker 引擎 |
| 容器反复重启 | 查看日志，检查 PFX 路径、密码、读取权限和 `/data` 写权限 |
| 本机可用，客户端超时 | 检查 `RELAY_BIND`、端口映射、DNS 和防火墙。默认只绑定回环 |
| 健康检查通过，连接仍失败 | 检查 WSS 转发、代理超时、Viewer 激活状态、Host 在线状态和实际访问模式 |
| UUID 变化或设备消失 | 暂停连接，核对数据卷与数据库路径，确认没有误用空卷 |
| 调整访问模式没有生效 | 检查管理后台已保存的模式。容量和带宽限制见[Relay 设计](../design/P2P-RELAY-DESIGN.md#阶段-c-自建-relay) |

## 验收范围

| 验收项 | 结果 |
| --- | --- |
| GHCR 主分支发布双架构索引，匿名拉取并核对两种平台、摘要和源码提交 | 通过 |
| AMD64 和 ARM64 原生构建、同一索引自动选择平台及 HTTPS 重建检查 | 通过 |
| AMD64 和 ARM64 分平台导出与导入，校验归档、源码版本与 SQLite 库架构 | 通过 |
| 非 root 启动、HTTPS 健康检查、目录查询、邀请码签发与授权列表 | 通过 |
| 停机复制数据库，保留数据卷重建容器后服务器 UUID 不变 | 通过 |
| AMD64 与 ARM64 原生并发中转、超限拒绝、会话回收和性能门槛 | 通过 |
| AMD64 与 ARM64 六档压力测试和 32 会话持续传输 10 分钟 | 通过 |
| AMD64 与 ARM64 连续 60 分钟保持 32 个会话，手动仅测试模式跳过发布 | 通过 |

**未测试**　Git 版本标签触发发布、公网域名与反向代理、跨 NAT 真机连接、120 分钟长稳、每周定时触发、真实公网并发容量和备份恢复后的生产回退。
