# ExitLink

[English](README.en.md) · [架构与发布](docs/architecture.md) · [交给 AI 代部署](docs/ai-deploy-prompt.md)

ExitLink 是一个单管理员的 Xray 面板。添加 SOCKS5 上游或选择本机直出，即可复制 VLESS-REALITY、VMess 和 SOCKS5 客户端链接。面板管理 Xray 进程，不需要 Docker、外部数据库或单独的 Xray 服务。

## 安装

### 一键部署脚本（会自己判断系统怎么装）

不想逐条敲命令，直接跑部署脚本。它会先摸清这台机器的情况，再选一条路装下去：

| 机器情况 | 脚本走的路 | 结果 |
|---|---|---|
| Debian 12 / Ubuntu 22.04+ / AlmaLinux 9 等，glibc ≥ 2.34 且有 systemd | 原生 systemd 安装（调用 `install.sh`） | 程序 `/opt/exitlink`，数据 `/opt/exitlink/data`，面板 `https://IP:5080` |
| CentOS 7 / 8、Rocky 8、AlmaLinux 8、Ubuntu 20.04 等，glibc < 2.34 | Docker 方案：不升级系统，用一个 Debian 12 运行环境跑程序 | 程序 `/root/exitlink-app`，数据 `/opt/exitlink/data`，面板 `http://IP:5080` |

```bash
# 下载并运行（root）
curl -fsSL https://github.com/lkxkk7680-eng/exitlink2/releases/latest/download/exitlink-deploy.sh -o /root/exitlink-deploy.sh
sudo bash /root/exitlink-deploy.sh --check    # 只看它会走哪条路，不动手
sudo bash /root/exitlink-deploy.sh            # 真正安装 / 升级
```

常用参数：`--version v1.6.1` 指定版本，`--docker` / `--native` 强制路线，`--port 5080` 改 Docker 方案的面板端口，`--package ./exitlink-linux-x64.tar.gz` 用本地包（GitHub 下不动时），`--dry-run` 只打印步骤，`--rebuild-image` 重建 Docker 运行环境。

**固定下载链接（永远指向最新正式版，链接里不出现版本号，发新版也不用改）：**

| 用途 | 链接 |
|---|---|
| 一键部署 / 升级（推荐，就用它） | `https://github.com/lkxkk7680-eng/exitlink2/releases/latest/download/exitlink-deploy.sh` |
| 原生安装脚本 | `https://github.com/lkxkk7680-eng/exitlink2/releases/latest/download/install.sh` |
| 原生一键升级脚本 | `https://github.com/lkxkk7680-eng/exitlink2/releases/latest/download/exitlink-update.sh` |
| 程序包（本地安装 / 离线） | `https://github.com/lkxkk7680-eng/exitlink2/releases/latest/download/exitlink-linux-x64.tar.gz` |
| 程序包校验值 | `https://github.com/lkxkk7680-eng/exitlink2/releases/latest/download/exitlink-linux-x64.tar.gz.sha256` |

`latest` 由 GitHub 自动指向最新一个正式 Release（预发布和草稿不算），所以上面这些地址长期有效，客户不用关心现在是 v1.9.2 还是 v1.9.2.1。想固定到某个版本，才把 `latest/download` 换成 `download/v1.9.2.1`。

升级就是重跑同一条命令：程序目录被新版本覆盖，`appsettings.json` 与数据目录自动保留。Docker 方案里脚本还会把老部署放在程序目录下的 `data/exitlink.db` 搬到 `/opt/exitlink/data`，避免升级连带清库。

### 原生安装（手动）

适用于原生安装的 Linux x86_64 / ARM64，例如 Debian 12、Ubuntu 22.04 及更新版本。发布包已包含 .NET 运行时和 Xray，不需要另外安装 .NET。安装脚本会先检查运行环境：缺少 curl、CA 证书、OpenSSL、libstdc++ 等组件时，用 apt、dnf/yum 或 zypper 自动安装；glibc 过旧的系统（如 CentOS 7）会在切换版本前报错退出，不影响正在运行的版本。请从可信来源获取并检查 `install.sh`、发布包和校验文件。

```bash
# 从 GitHub Release 安装最新正式版（地址里不用带版本号）
# 没有 curl 时，可以用 wget -O install.sh 加同一个地址下载
curl -fsSLO https://github.com/lkxkk7680-eng/exitlink2/releases/latest/download/install.sh
sudo bash install.sh lkxkk7680-eng/exitlink2

# 尚未发布到远端时，使用本地包和同名 .sha256 文件
sudo bash install.sh --local ./artifacts
```

安装完成后用 `sudo exitlink` 管理服务，见「维护」。

新装和升级都默认通过 **`https://服务器公网IPv4:5080`** 访问，无需 SSH 隧道。请先在云安全组和系统防火墙中仅对可信管理 IP 放行 TCP 5080，**不要开放 Xray 管理端口 10085**。安装器不会自动放行端口。优先读取网卡地址，没有公网 IPv4 时尝试查询 ipify；NAT 环境需确认端口转发和实际入口 IP。

**旧版仅本机的安装也会切换到公网模式**，原管理员与密码保持不变。升级前先备份并确认管理员密码足够强。需要私有部署时，每次安装或升级都在安装来源前加 `--loopback`，不要直接使用 `exitlink update`。公网模式监听所有 IPv4 网卡，自动检测的地址用于提示和证书；NAT 下可用 `--public=公网IPv4` 覆盖地址。以下命令二选一：

```bash
sudo bash install.sh --local .             # 默认公网，自动识别 IP
sudo bash install.sh --loopback --local .  # 仅本机访问
```

**HTTP 跳转**：公网模式下，浏览器访问 `http://服务器IP:5080/` 会跳转到 `https://服务器IP:5080/`，保留路径和查询参数。若 TCP 80 空闲且公网可达，省略端口访问 `http://服务器IP/` 也会跳转。80 已被其他服务占用或分配给 Xray 时，5080 仍能独立跳转。明文请求不处理登录或表单提交。请直接使用 HTTPS 登录，不要通过 HTTP 发送敏感信息。`--loopback` 不监听 80。

**公网 HTTPS 证书**：默认安装即同意 [Let's Encrypt 订户协议](https://letsencrypt.org/repository/)，公网 IP 将记录在证书透明度日志中。签发和续期复用 **TCP 80** 的 HTTP 跳转服务，验证路径直接返回 HTTP-01 应答。仅当 80 被占用或分配给 Xray 时，才临时使用 **TCP 443**（TLS-ALPN-01），验证结束后释放 443。请确保实际使用的验证端口可从公网访问。防火墙拦截 80 不等同于本机占用，不会触发切换。已配置给 Xray 的 443 不用于验证，即使它正在重启。两个端口都不可用时不会停止已有服务，面板始终使用 5080。服务器还需能解析 DNS 并出站访问 HTTPS。无需域名、Certbot 或反向代理。若不希望申请，新装和升级时都使用 `sudo bash install.sh --self-signed --local .`；`--loopback` 也不申请。

服务启动时检查 IP 和缓存证书，每小时检查一次，到期前 72 小时内自动续期、热切换。`sudo exitlink cert status` 查看进度及到期时间。签发失败不停止服务，保留未过期的旧证书，30 分钟后重试，连续失败间隔最长 4 小时。排查 80/443 端口占用、安全组、NAT 映射后执行 `sudo exitlink cert retry` 可提前检查，不会强制重签有效证书。自动识别模式在服务重启时重新检测地址。

没有有效公网证书时使用自签名证书。**不要直接跳过浏览器警告**。请等待受信证书生效，或在可信终端核对自签名证书的 SHA-256 指纹：`sudo openssl x509 -in /opt/exitlink/data/panel.crt -noout -fingerprint -sha256`。此指纹只适用于本机或回退证书。不要分享 `panel.pfx`、`panel-acme.pem`、`acme-account.pem`。仅本机模式可在自己电脑上执行 `ssh -N -L 5080:127.0.0.1:5080 user@server` 后访问 `https://127.0.0.1:5080`。

## 首次使用

1. 打开安装器输出的面板地址，未初始化时会自动进入「创建管理员账号」，无需专属链接。**首个完成向导的人将成为唯一管理员。请在安装前限制面板访问，并立即完成设置。**
2. 设置管理员账号和强密码（公网和本机模式默认均至少 6 个字符，允许纯数字；公网建议使用更长的随机密码）。进入「对外地址」时，服务器会在后台向 ipify 或 icanhazip 查询公网 IP，并预填对外地址。请核实地址，尤其注意 NAT 或代理环境。可改用直接解析到服务器的域名，不带协议、端口或路径，不要启用 CDN 代理。
3. 默认勾选 VLESS-REALITY（443）、VMess（10086）和 SOCKS5（5001）。可取消不需要的协议，至少保留一种。所有节点共用开关，端口不能重复。
4. 开启 VLESS 时，自动生成 REALITY 密钥或输入已有私钥。Short ID 随机生成。首次进入 REALITY 步骤时，服务器会自动并行检测 Apple、Cloudflare 和 Amazon，选择证书有效、支持 TLS 1.3 和 HTTP/2 且连接最快的站点，填入目标地址和 Server Names。可点「自动检测」重试，也可直接选站或手动填写。检测失败不会修改原值。手动填写时，目标使用服务器可访问的 `域名:443`，Server Names 第一项与目标域名一致。
5. 默认勾选「同时创建一个本机直出节点」，不需要时可取消勾选。确认后自动登录，向导关闭。进入「出口节点」可添加上游、复制链接，或点击协议旁的二维码图标，选择协议后用手机客户端扫码导入。二维码含节点凭据，请勿公开分享。

**SOCKS5 上游节点的入站账号密码与上游完全相同，链接包含这些凭据。** 只向可信用户分享，并在可信网络或加密隧道中使用 SOCKS5。开启该协议时，已启用节点的用户名不能重复。本机直出使用节点 UUID 和随机密码。

## 节点与设置

- 批量导入每行一个上游，支持 `地址 端口 用户名 密码`、`地址:端口:用户名:密码`、`socks://用户名:密码@地址:端口#备注`。链接也可使用 `socks5://`，`#备注` 可省略。账号、密码和备注支持 URL 百分号编码。地址、端口、用户名都相同的行会跳过。
- 节点变更通过 gRPC 热更新。「在线连接」按源 IP 汇总归属节点。节点列表展示本次内核启动后的流量；「流量」页在内存中保留最近 14 天的每日用量，面板重启后清零。
- 只改对外地址不会重启 Xray。修改协议、端口、REALITY 或启动模板时，面板会先校验配置，再重启 Xray；切换失败时尝试恢复旧配置。重启会断开现有连接。更换密钥后要重新分发 VLESS 链接。

## AI 助手（站内）

代理日志页右下角常驻一个可拖动的 AI 浮窗，接任意 OpenAI 兼容接口（运维中心 → AI 诊断，填 BaseUrl / 模型名 / Key）：

- 整站都能问：节点还剩多少流量、多久到期、谁在线、最近哪里报错、哪个节点慢
- 走 function calling，会自己调工具查 `节点列表 / 节点详情 / 代理日志 / 在线 / 站点状态 / 订阅`，并可按需触发节点探测
- 启停节点、清零用量属于写操作，先弹确认再执行，审计里记 actor `AI 助手`
- 浮窗可拖动，1 分钟不动自动缩成边上的小球，点一下展开；位置记在浏览器本地
- 模型不支持 function calling 时自动退化成「附一份站点摘要再问」的单轮模式

给外部 AI（豆包 / ChatGPT / Claude 等）接管这台机器用的操作手册在 [`skills/exitlink-console/SKILL.md`](skills/exitlink-console/SKILL.md)：页面地图、排障剧本、升级备份命令、写操作约定都在里面。

## 维护

### 面板更新

从 GitHub Release 安装后，面板启动时和之后每 6 小时检查一次正式版（`vX.Y.Z`）。发现更高版本时，顶部版本号会显示新版提醒。点击提醒或打开「系统更新」可手动检查、查看发布说明。**检查不会安装或重启**，你可以等到维护窗口再操作。本地包和源码运行不联网检查。

先备份数据，再点击「升级到…」→「确认升级并重启」。Web 升级保留仅本机/公网模式、固定 IP 或自动检测、证书设置。重启会断开所有代理连接，等待页会在服务恢复后返回。失败时请查看 `sudo journalctl -u 'exitlink-update@*'` 和 `sudo exitlink logs`。程序回退不会还原数据库。

旧版需先用新版 `install.sh` 从 GitHub 升级一次，安装面板更新组件；请带上原有的 `--loopback`、`--self-signed` 或 `--public=IPv4` 等适用参数。

### 测试通道（测试版专用，不影响正式版）

测试版和正式版用的是两套地址，互不顶替：

| | 正式版 | 测试版 |
| --- | --- | --- |
| 地址 | `releases/latest/download/...` | 测试包在 `releases/download/vX.Y.Z-test.N/...`，升级脚本固定用 `releases/download/test-channel/...` |
| 版本号 | `v1.9.2.1` | `v1.10.0-test.3` |
| 谁在跑 | 生产服务器 | 只给自己验收的测试机 |

正式版的 `latest` 链接天然不包含预发布版，所以测试版发多少都不会把正式版的下载链接改掉。

测试机上一键升级（只认 `-test.N` 的预发布版，永远不会装到正式版上）：

```bash
curl -fL --retry 3 -o /root/exitlink-test-upgrade.sh \
https://github.com/lkxkk7680-eng/exitlink2/releases/download/test-channel/exitlink-test-upgrade.sh
bash /root/exitlink-test-upgrade.sh            # 有更新的测试版就升，没有就什么都不做
bash /root/exitlink-test-upgrade.sh --check    # 只看版本，不动系统
bash /root/exitlink-test-upgrade.sh --tag v1.10.0-test.2   # 指定某个测试版
```

挂 cron 每天自动看一眼（日志留在 `/var/log`）：

```bash
30 4 * * * bash /root/exitlink-test-upgrade.sh >> /var/log/exitlink-test-upgrade.log 2>&1
```

测试版验收通过后，同一份代码会重新打正式 tag 走正式通道；测试机想退回正式版，重跑正式部署脚本即可（数据目录不动）：

```bash
curl -fL --retry 3 -o /root/exitlink-deploy.sh \
https://github.com/lkxkk7680-eng/exitlink2/releases/latest/download/exitlink-deploy.sh
bash /root/exitlink-deploy.sh
```

### v1.10 测试版带了什么

三批按顺序发在同一条测试通道上，`bash /root/exitlink-test-upgrade.sh` 会一路跟到最新那批。

| 批次 | 内容 |
| --- | --- |
| `test.1` | 客户维度（客户名下看用量）、用量预测、每日摘要推送、一键排障报告 |
| `test.2` | 上游连续失败自动切备用节点、加密备份/恢复（`.elbk`，AES-256-GCM + PBKDF2）、运行设置「预览改动」diff、客户自助页订阅/Clash 修复与复制订阅地址修复（TOTP 早已内置） |
| `test.3` | 运维中心 → 工具箱：30 秒抓包（tcpdump → `.pcap` 下载）、只读 API Token + `/api/v1`；趋势弹窗里加「服务器侧测速曲线」（24 小时延迟/带宽，可一键测速）；AI 助手新增 `speed_test`、`customer_list`、`traffic_today` |

只读 API 的用法（令牌在 运维中心 → 工具箱 创建，只显示一次）：

```bash
curl -H "Authorization: Bearer <token>" http://<面板地址>/api/v1/summary
curl -H "Authorization: Bearer <token>" http://<面板地址>/api/v1/nodes
curl -H "Authorization: Bearer <token>" http://<面板地址>/api/v1/customers
curl -H "Authorization: Bearer <token>" "http://<面板地址>/api/v1/usage?days=7"
```

抓包需要服务器上有 `tcpdump` 且面板有 `CAP_NET_RAW`：`yum install -y tcpdump` 或 `apt-get install -y tcpdump`；Docker 部署的容器通常没这个权限，在外层机手动 `tcpdump -i any -w /tmp/a.pcap` 一样能抓。

### 命令行管理

安装脚本会创建管理命令 `exitlink`。`sudo exitlink` 打开菜单，也可以直接带子命令：

```bash
sudo exitlink status            # 版本、服务和初始化状态
sudo exitlink logs -f           # 跟踪日志，Ctrl+C 退出
sudo exitlink restart           # 重启会断开所有代理连接
sudo exitlink reset-password    # 重置管理员密码
sudo exitlink setup-url         # 查看面板地址，未初始化时自动进入向导
sudo exitlink update            # 升级到最新正式版，也可以指定 vX.Y.Z
sudo exitlink uninstall         # 卸载并保留数据；加 --purge 同时删除数据和 exitlink 用户
```

重置密码时按提示输入新密码，不要写在命令行里。重置后旧的登录全部失效，已经打开的页面也会在 1 分钟内退出。

升级前先用 `sudo exitlink stop` 停止服务，再完整备份 `/opt/exitlink/data`（数据库、密钥、证书、启动配置等），保留所有者和权限。备份、日志和分享链接均可能含敏感信息。`exitlink update` 使用目标版本自带的安装脚本，数据目录不变，新版本没有就绪时自动切回上一版；`/opt/exitlink/releases` 只保留当前和上一版程序。程序回退不会恢复数据库，需要时配套还原备份。用本地包安装的服务器，用新版本的 `install.sh --local` 升级。

`exitlink` 位于 `/usr/local/bin`。如果 sudo 提示找不到命令（secure_path 不含该目录），改用 `sudo /usr/local/bin/exitlink`。

### 网络检查与 BBR（可选）

```bash
exitlink network                # 只读：CPU、内存、TCP 算法、网卡队列和 conntrack 用量
sudo exitlink network bbr       # 保存当前算法，将整机 TCP 默认拥塞控制改为 BBR
sudo exitlink network restore   # 撤销 ExitLink 设置的 BBR
```

安装和升级不自动调参。建议在业务高峰执行检查；未安装 `tc` 时只能看到系统默认队列。命令不接管网卡队列，不调大连接跟踪表或 TCP 缓冲区，不增加常驻进程。**BBR 不是节点限速，也不作用于 UDP。**

启用前需确认内核支持 BBR，并允许修改系统参数。此设置影响整台服务器，不会重启服务。已有连接和已打开的监听套接字可能继续使用原算法；如需重建监听，请在维护窗口运行 `sudo exitlink restart`（会断开连接）。

原值和设置保存在 `/etc/sysctl.d/90-exitlink-bbr.conf`。已有 BBR 不会被接管。重启后可用 `exitlink network` 核对实际算法；其他系统配置可能有更高优先级。恢复时，若管理员已切换为其他算法，则只移除本工具的配置；手动编辑过的文件不会被覆盖或删除。**卸载会保留整机设置**，如需撤销请先执行 `network restore`。

## 源码运行

安装 .NET 10 SDK。在 Linux 仓库根目录执行：

```bash
bash scripts/fetch-xray.sh  # 需要 unzip
export XRAY_TEST_BINARY="$PWD/tools/xray/xray"
dotnet test
dotnet dev-certs https --trust
dotnet run --project src/ExitLink.Web
```

也可以通过 `Xray__BinaryPath` 指定已有的可执行文件，Windows 默认使用 `tools/xray/xray.exe`。不要另外启动它。开发环境默认数据在仓库的 `data/`，重置密码用 `dotnet run --project src/ExitLink.Web -- reset-password`。

## 许可证

ExitLink 自有代码见 [MIT](LICENSE)。Xray 和相关协议定义见 [MPL-2.0](LICENSES/MPL-2.0.txt) 及[第三方声明](THIRD_PARTY_NOTICES.md)。
