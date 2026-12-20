# 用 Docker 部署 RelaxDesk 中转服务器

`RelaxDesk.Rendezvous` 将设备目录、P2P 信令、WSS 中转和可选的 Web 管理后台打在同一镜像中。Host 和 Viewer 向服务器发起出站连接。只使用设备 ID 和中转时，Host 无需将 `48200` 端口映射到公网。

仓库提供 [Dockerfile](../../packaging/relay/Dockerfile) 和 [Compose 模板](../../packaging/relay/compose.yaml)。当前发布流程没有推送公共镜像。本文的 `relaxdesk-relay:<版本>` 指自行构建或从可信归档导入的本地标签。**已有镜像 tar 包可从[第二步](#2-导入镜像并准备配置)开始。**

## 1. 构建 Linux x64 镜像

构建机需要 Git、.NET SDK 11.0.100 同功能带的稳定补丁、Node.js 和 npm（[管理后台依赖](../design/RELAY-VIEWER-ACCESS.md#从源码构建管理后台)），以及可运行 Linux 容器的 Docker。发布项目会自动构建并嵌入 Angular 管理页面。无需编译 Windows 客户端。

在仓库根目录用 PowerShell 7.4 或更高版本运行，确保 Docker 引擎使用 Linux x64。请使用与客户端匹配的源码。下面以提交号命名镜像，也可自行选择尚未使用的标签。

```powershell
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$tag = git rev-parse --short HEAD
$publish = "build/relay-publish-$tag"
if (Test-Path $publish) { throw '请使用新的发布目录' }
dotnet publish src/RelaxDesk.Rendezvous -c Release -r linux-x64 --self-contained false -p:UseAppHost=false -o $publish
docker build -f packaging/relay/Dockerfile -t "relaxdesk-relay:$tag" $publish
docker image inspect "relaxdesk-relay:$tag" --format '{{.Os}}/{{.Architecture}} {{.Config.User}}'
```

预期输出 `linux/amd64 app`。Dockerfile 只复制发布目录，**不要把仓库根目录用作构建上下文**。证书、数据库和部署配置均放在镜像外。构建机和部署机使用同一 Docker 引擎时可跳过导出与导入。

部署机需要使用同一版本的 Compose 模板和配置样例。跨机器部署时，将下列命令生成的 tar 和校验文件，以及 `packaging/relay/` 中的 `compose.yaml` 和 `relay.env.example` 一起传到服务器上的独立部署目录。

```powershell
$archive = "relaxdesk-relay-$tag.tar"
docker image save -o "build/$archive" "relaxdesk-relay:$tag"
$hash = (Get-FileHash "build/$archive" -Algorithm SHA256).Hash
"$hash  $archive" | Set-Content "build/$archive.sha256" -Encoding ascii
```

## 2. 导入镜像并准备配置

部署示例使用 Linux x64、Docker Engine 和 Docker Compose v2 或更高版本。以下 Bash 命令均在部署目录运行。无需在部署机安装 .NET 或 Node.js。

```bash
# 把版本替换为实际文件名中的标签
tag='替换为版本'
sha256sum -c "relaxdesk-relay-$tag.tar.sha256" &&
  docker image load -i "relaxdesk-relay-$tag.tar"
docker image ls relaxdesk-relay
```

核对包来源、校验值与导入后显示的标签。首次部署时把 [配置样例](../../packaging/relay/relay.env.example) 复制为 `.env`，不要覆盖已有配置。

```bash
umask 077
test -e .env || cp relay.env.example .env
chmod 600 .env
```

将覆盖服务域名且包含私钥的证书放在 `compose.yaml` 同目录，文件名为 `relay.pfx`。镜像以非 root 用户 `app` 运行，需授予该用户读取 PFX 的权限。只读挂载不会自动赋予文件读取权限。可用 `docker run --rm --entrypoint id "relaxdesk-relay:$tag"` 查看镜像内的 UID 和 GID。

用编辑器填写 `.env`。不要把证书、密码或填写后的配置提交到仓库。包含 `$` 或 `#` 的密码可用单引号包裹。示例通过环境变量把密码传给 Kestrel，能查看容器配置的用户也可能读到它。排障时使用 `docker compose config --quiet`，避免输出完整配置。

| 变量 | 填写方式 |
| --- | --- |
| `RELAY_IMAGE` | 必填，填入完整本地镜像名和标签。模板仅使用本地镜像 |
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

升级会中断现有中转连接。先准备新镜像，在维护窗口停止服务，再备份整个数据目录。

```bash
set -e
umask 077
backup="backup-$(date +%Y%m%d-%H%M%S)"
mkdir "$backup"
docker compose stop relay
docker cp "$(docker compose ps -aq relay):/data/." "$backup/"
test -s "$backup/rendezvous.db"
```

保留原镜像标签和原配置。更新 `.env` 中的 `RELAY_IMAGE`，保留原 `RELAY_VOLUME`，执行 `docker compose up -d --force-recreate`。更换 PFX 或密码时也要重建容器。检查健康状态、服务器 UUID、Host 原设备 ID 和已授权 Viewer 的连接。如果需要回退，先停止新容器，再使用旧镜像与对应备份，恢复时保持文件可由 `app` 读写。

临时停止使用 `docker compose stop`。移除容器和项目网络使用 `docker compose down`。模板使用[外部命名卷](https://docs.docker.com/reference/cli/docker/compose/down/)，请单独保管数据卷和备份。

## 故障排查

| 现象 | 优先检查 |
| --- | --- |
| 找不到镜像 | `docker image ls relaxdesk-relay` 中的标签是否与 `RELAY_IMAGE` 一致，是否在同一 Docker 引擎导入 |
| 容器反复重启 | 查看日志，检查 PFX 路径、密码、读取权限和 `/data` 写权限 |
| 本机可用，客户端超时 | 检查 `RELAY_BIND`、端口映射、DNS 和防火墙。默认只绑定回环 |
| 健康检查通过，连接仍失败 | 检查 WSS 转发、代理超时、Viewer 激活状态、Host 在线状态和实际访问模式 |
| UUID 变化或设备消失 | 暂停连接，核对数据卷与数据库路径，确认没有误用空卷 |
| 调整访问模式没有生效 | 检查管理后台已保存的模式。容量和带宽限制见[Relay 设计](../design/P2P-RELAY-DESIGN.md#阶段-c-自建-relay) |

## 验收范围

| 验收项 | 结果 |
| --- | --- |
| Linux x64 镜像构建、导出和导入 | 通过 |
| 非 root 启动、HTTPS 健康检查、目录查询、邀请码签发与授权列表 | 通过 |
| 停机复制数据库，保留数据卷重建容器后服务器 UUID 不变 | 通过 |
| 隔离容器并发连接、传输、断开与容量回收 | 通过 |

**未测试**　公网域名与反向代理、跨 NAT 真机连接、长期负载、备份恢复后的生产回退，以及 ARM64 镜像。
