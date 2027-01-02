<p align="center">
  <img src="src/ExitLink.Web/wwwroot/mark.svg" width="72" height="72" alt="">
</p>
<h1 align="center">ExitLink</h1>
<p align="center"><strong>自托管的 Xray 出口节点管理面板</strong></p>
<p align="center">
  <a href="README.en.md">English</a> ·
  <a href="https://github.com/exitlink-team/exitlink2/releases">下载发行版</a> ·
  <a href="#快速开始">快速开始</a> ·
  <a href="docs/architecture.md">架构与构建</a> ·
  <a href="https://github.com/exitlink-team/exitlink2/issues">反馈问题</a>
</p>

ExitLink 让一台 Linux 服务器通过同一组入站端口提供多个网络出口。管理员可以选择本机直出，也可以接入已有的 SOCKS5 上游，再为每个出口生成客户端链接和二维码。

例如，创建一个本机直出节点和一个 SOCKS5 上游节点后，两条 VLESS 链接可以共用服务器的 `443` 端口。客户端切换链接即可切换出口，无需为每个节点单独开放端口。

ExitLink 采用单管理员、单实例设计。面板负责启动和管理 Xray，配置保存在本机 SQLite 数据库中。Linux 发行包内置 .NET 运行时和 Xray，无需 Docker、外部数据库或独立的 Xray 服务。

## 主要功能

| 功能 | 说明 |
| --- | --- |
| 出口管理 | 添加、编辑、启停节点，批量导入 SOCKS5 上游并跳过重复记录。 |
| 客户端配置 | 支持 VLESS + REALITY、VMess 和 SOCKS5，可按协议批量复制链接，或通过本地生成的二维码导入。 |
| 配置同步 | 节点变更通过 gRPC 增量同步。修改入站端口、协议或 REALITY 参数时，先校验配置，再重启 Xray；失败时尝试恢复旧配置。 |
| 连接与流量 | 按来源 IP 查看在线连接及对应节点，查看节点上下行流量和最近 14 天的每日用量。 |
| 运维 | 支持面板 HTTPS 证书自动续期、命令行管理和管理员确认升级。 |

## 快速开始

**运行环境：** Linux x86_64 或 ARM64，使用 glibc 和 systemd，例如 Debian 12、Ubuntu 22.04 或更新版本。安装需要 root 权限。以下命令安装 GitHub 上的最新正式版，各版本的功能差异见[发行说明](https://github.com/exitlink-team/exitlink2/releases)。

**推荐服务器提供商：** [NodeMach](https://www.nodemach.com/welcome?vcd=c54619a9)

> [!IMPORTANT]
> 新安装无需初始化令牌，**第一个完成设置的人将成为唯一管理员**。请在安装前限制管理端口的访问来源，或选择仅本机访问。安装器不会自动放行端口。

### 1. 获取安装脚本

```bash
curl -fsSL -o install.sh https://github.com/exitlink-team/exitlink2/releases/latest/download/install.sh
```

执行前请审阅 `install.sh`。脚本会检测处理器架构、检查系统依赖并校验安装包的 SHA-256。校验值用于发现下载损坏，不能替代对发布来源的验证。

### 2. 选择面板访问方式

以下两种方式任选其一。面板的访问方式不影响客户端使用的入站端口。

**仅本机访问**：适合通过 SSH 管理服务器，不需要对外开放面板端口。

```bash
# 在服务器上安装
sudo bash install.sh --loopback exitlink-team/exitlink2
```

```bash
# 在自己的电脑上运行，替换 SSH 用户名和服务器地址，保持连接
ssh -N -L 5080:127.0.0.1:5080 user@server
```

在浏览器中打开 `https://127.0.0.1:5080`。此模式使用自签名证书，请按下方说明核对指纹。

**公网 HTTPS（安装器默认）**：面板监听所有 IPv4 网卡。先在云安全组和系统防火墙中将 TCP `5080` 限制为可信管理 IP，再执行以下命令。默认向 Let's Encrypt 申请证书，意味着接受其[订户协议](https://letsencrypt.org/repository/)，公网 IP 会出现在证书透明度日志中。如不希望申请，请在仓库名前加 `--self-signed`。

```bash
sudo bash install.sh exitlink-team/exitlink2
```

打开安装器输出的 `https://服务器公网IPv4:5080`。自动签发通常需要公网可访问 TCP `80`。**不要对外开放 Xray 管理端口 `10085`。**

<details>
<summary>核对自签名证书、排查公网证书签发问题</summary>

如果浏览器提示证书不受信任，请先等待公网证书生效，或在可信的服务器终端运行以下命令，将输出与浏览器所示证书的 SHA-256 指纹逐字核对。指纹不一致时不要输入凭据。

```bash
sudo openssl x509 -in /opt/exitlink/data/panel.crt -noout -fingerprint -sha256
```

此指纹仅适用于自签名证书。公网证书的签发和续期依赖 DNS 解析及出站 HTTPS：

- 默认使用 TCP `80` 完成 HTTP-01 验证。只有本机端口被占用或已分配给 Xray 时，才尝试临时使用 TCP `443` 完成 TLS-ALPN-01 验证。防火墙拦截 `80` 不会触发切换。已分配给 Xray 的 `443` 不用于验证。
- 公网模式下，`5080` 和可用的 `80` 会将普通 HTTP 页面请求重定向到 HTTPS。请直接使用 HTTPS 登录，不要通过明文 HTTP 发送密码。
- 服务启动时及之后每小时检查证书，在到期前 72 小时内自动续期并热切换。失败时保留仍有效的证书，首次重试间隔为 30 分钟，最长为 4 小时。
- 使用 `sudo exitlink cert status` 查看状态。修复端口、NAT 或防火墙问题后，用 `sudo exitlink cert retry` 提前检查，无需重启 Xray。

</details>

<details>
<summary>指定版本、NAT 环境与本地安装包</summary>

安装器优先检查本机网卡，必要时通过 ipify 查询公网 IPv4。自动模式在重启时重新检测。NAT 环境请核实外部地址和端口转发；`--public=IPv4` 只指定展示和证书使用的地址，不限制访问来源。

以下为独立示例，请按需替换版本号或示例地址。安装选项放在仓库名或 `--local` 前。

```bash
# 指定正式版标签，使用对应版本的安装脚本
sudo bash install.sh --loopback exitlink-team/exitlink2 vX.Y.Z

# 指定公网 IPv4，使用自签名证书
sudo bash install.sh --self-signed --public=192.0.2.10 exitlink-team/exitlink2

# 本地目录中需有对应架构的 .tar.gz 和同名 .tar.gz.sha256 文件
sudo bash install.sh --loopback --local ./artifacts
```

安装器会尝试通过 apt、dnf/yum 或 zypper 补齐依赖。若 glibc 等运行库不兼容，会在停止旧服务前退出。本地安装包不关联 GitHub 更新源。

</details>

### 3. 创建第一个节点

1. **创建管理员。** 首次打开面板会自动进入向导。密码至少 6 个字符，建议使用密码管理器生成的长随机密码。
2. **确认对外地址。** 填写客户端能访问的服务器 IP 或直连域名，不带协议、端口和路径。向导会通过 ipify 或 icanhazip 预填公网 IP；在 NAT 环境中请手动核实。
3. **选择入站协议。** 默认端口为 VLESS + REALITY `443`、VMess `10086`、SOCKS5 `5001`。至少保留一种，各端口不能重复。仅向客户端开放实际启用的端口。
4. **配置 REALITY。** 启用 VLESS 时，生成密钥或导入已有私钥。可自动检测目标站点，也可手动填写 `域名:443`，并将该域名放在 Server Names 首位。
5. **导入客户端。** 保留默认的「同时创建一个本机直出节点」，确认后进入「出口节点」，复制链接或扫描二维码。已有 SOCKS5 上游时，也可以取消直出选项，随后使用「快捷导入」。

> [!WARNING]
> 链接和二维码包含访问凭据。使用 SOCKS5 入站连接上游节点时，客户端使用的就是上游账号和密码，面板也会明文显示这些凭据。请勿公开分享链接、二维码或未脱敏的截图。SOCKS5 本身不加密传输，请在可信网络或加密隧道中使用。

## 节点与网络

**出口国家：** 将面板服务的环境变量 `IpInfo__Token` 设为自己的 IPinfo token 并重启，即可启用 IPinfo Lite。面板只发送公网出口 IP，只取两位国家码，在内存中缓存 24 小时。域名和内网地址不外发。未配置或查询失败时使用内置离线库。不要把 token 写入仓库或安装包。

**导入前请注意：** 启用核验后，「核验并导入」会将待新增的上游 SOCKS 用户名通过 HTTPS 直接发送给供应商，不经过 ExitLink 中转。不发送上游地址、端口、密码或备注。请先确认你有权分享用户名。

<details>
<summary>批量导入格式与账号归属核验</summary>

每行一个上游，支持 IP 或域名。以下为示例数据，任选一种格式：

```text
proxy-a.example.org 1080 userA passwordA
proxy-b.example.org:1080:userB:passwordB
socks5://userC:passwordC@proxy-c.example.org:1080#example
```

链接也支持 `socks://`。备注可省略，账号、密码和备注支持 URL 百分号编码。地址、端口和用户名均相同的记录会跳过。启用 SOCKS5 入站时，已启用节点的用户名必须唯一。本机直出节点使用 UUID 和随机密码。

普通源码版不包含外部核验服务。发行版通过 `ExitLink.Commercial.Policy.dll` 直连 `https://admin.quanqiudaili.com/externalapi/tool/account_verify`，不需要激活或绑定客户主机。若发行包附带供应商允许分发的核验凭据，安装后自动读取；没有有效凭据则跳过核验。`IpEntryService__AccountVerifyCredentialFile` 可指定本机覆盖文件的绝对路径，`IpEntryService__AccountVerificationEnabled=false` 可关闭核验，修改后重启面板。不要在安装包中放入特权密钥：能在客户机器上自动解密的凭据也能被客户提取。重置后需要更新凭据或安装包。

核验只在快捷导入时进行。每批最多 100 个不同用户名，另按编码长度拆分。每个面板的本地保护上限为滚动一分钟 10 次（含重试），供应商可能另设共享额度。临时网络故障或部分 5xx 最多重试一次，整次核验预算 5 秒。限流按 Retry-After 等待下次核验，鉴权失败时暂缓请求。保留已核验的结果，未确认的条目按未知导入。IP 和域名上游都按用户名核验。仅在接口明确返回该用户名的归属时判定；含逗号等无法表示的用户名、缺项、超额、超时或失败均保留「未知」，不阻止导入，也不自动补查。核验结果不代表上游密码正确或节点可用。

</details>

<details>
<summary>流量统计、配置变更与 BBR</summary>

节点计数从本次 Xray 启动开始。「流量」页在内存中保留最近 14 天的每日用量，面板重启后清零，不适合作为计费依据。

仅修改对外地址不会重启 Xray，已导出的链接不会自动更新。更换 REALITY 密钥后需重新分发 VLESS 链接。修改入站协议、端口、REALITY 或启动模板会重启 Xray，并断开现有连接。

安装和升级不会自动启用 BBR。内核支持时，`sudo exitlink network bbr` 可更改整机默认 TCP 拥塞控制算法，`sudo exitlink network restore` 可撤销此工具的设置。BBR 不作用于 UDP。已有连接和监听套接字可能继续使用旧算法。

配置保存在 `/etc/sysctl.d/90-exitlink-bbr.conf`。工具不接管原有 BBR 设置，也不会覆盖手动编辑过的配置。卸载时保留整机设置，如需撤销请先执行 `network restore`。

</details>

## 日常维护

运行 `sudo exitlink` 打开交互菜单，或直接使用下列命令。若 `sudo` 找不到命令，请使用完整路径 `/usr/local/bin/exitlink`。

| 命令 | 用途 |
| --- | --- |
| `sudo exitlink status` | 查看版本、服务和初始化状态 |
| `sudo exitlink setup-url` | 查看面板地址 |
| `sudo exitlink logs -f` | 持续查看日志，按 `Ctrl+C` 退出 |
| `sudo exitlink network` | 查看 TCP 拥塞控制算法、网络队列和连接跟踪状态 |
| `sudo exitlink cert status` | 查看公网证书状态及到期时间 |
| `sudo exitlink reset-password` | 交互式重置管理员密码，使旧会话失效 |
| `sudo exitlink restart` | 重启面板及 Xray，断开现有连接 |
| `sudo exitlink uninstall` | 卸载程序并保留数据；加 `--purge` 将同时删除数据和服务用户 |

### 备份与升级

通过 GitHub Release 安装后，面板在启动时及之后每 6 小时检查新正式版。**检查不会自动安装或重启。** 本地包和源码运行不检查在线更新。

1. **备份。** 在维护窗口执行 `sudo exitlink stop`，完整备份 `/opt/exitlink/data`，保留文件所有者和权限，再执行 `sudo exitlink start`。备份包含数据库、密钥和证书，请妥善保管。
2. **升级。** 在「系统更新」中查看发行说明，确认升级并重启。面板升级会保留原访问方式、IP 和证书设置。重启期间所有代理连接都会断开。
3. **验证。** 服务恢复后执行 `sudo exitlink status` 和 `sudo exitlink network`。若新版本未就绪，安装器会尝试切回上一版程序，**不会自动还原数据库**。可通过 `sudo journalctl -u 'exitlink-update@*'` 和 `sudo exitlink logs` 排查。

命令行 `sudo exitlink update` 可升级到最新正式版，也可追加版本标签，但会使用默认公网设置。仅本机、固定 IP 或自签名部署请使用面板升级，或用目标版本的安装脚本显式传入原参数。旧版缺少更新组件时需先通过 GitHub 安装脚本升级一次；本地包则使用新版脚本和 `--local`。

## 开发与贡献

在 Linux 上安装 .NET 10 SDK、Bash、curl 和 unzip，在仓库根目录运行：

```bash
bash scripts/fetch-xray.sh
export XRAY_TEST_BINARY="$PWD/tools/xray/xray"
dotnet test -c Release
dotnet dev-certs https --trust
dotnet run --project src/ExitLink.Web
```

开发数据默认保存在 `data/`。可通过 `Xray__BinaryPath` 指向已有的 Xray 可执行文件，Windows 默认路径为 `tools/xray/xray.exe`，无需单独启动。开发环境重置密码使用 `dotnet run --project src/ExitLink.Web -- reset-password`。

欢迎提交 [Issue](https://github.com/exitlink-team/exitlink2/issues) 或 Pull Request。报告问题时请提供版本、系统架构、复现步骤和脱敏日志。提交代码前请运行相关测试，并阅读[架构与构建说明](docs/architecture.md)。请勿上传数据库、私钥、节点凭据或真实部署地址。

## 许可证

ExitLink 的开源代码采用 [MIT 许可证](LICENSE)。Linux 发行包使用独立的商业运行时组件 `ExitLink.Commercial.Policy.dll` 执行账号核验及归属判断，并附 SHA-256 校验文件。普通源码构建不依赖此组件。

随包分发的 Xray 及相关协议定义遵循 [MPL-2.0](LICENSES/MPL-2.0.txt)。其他依赖及数据来源见[第三方声明](THIRD_PARTY_NOTICES.md)。
