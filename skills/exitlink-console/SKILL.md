---
name: exitlink-console
description: 操作与排障 ExitLink 转发面板（自建 Xray 出口节点管理台）。当用户要求查看/修改节点、查剩余流量与到期、看在线连接、排查客户「连不上/很慢/老断」、查代理日志、跑节点探测、管理订阅或升级面板时使用。也适用于让大模型接管一台已部署 ExitLink 的服务器做运维。
---

# ExitLink 控制台操作手册（给 AI 用）

ExitLink 是一个自建的 Xray 出口节点管理面板：本机（入口）跑 Xray，多个「节点」= 多个上游 SOCKS5 落地，每个节点有独立的入站用户、到期时间、流量配额，客户用订阅链接拿到配置。

一条链路永远分四段，排障时按段定位，不要一上来就怀疑 IP：

```
客户 → 本机入口（Xray inbound） → 出口节点（out_<id>_<协议>） → 目标网站
```

- 客户到入口断了：认证失败 / 入站拒绝 / 端口不通 → 账号、端口、客户本地网络
- 入口到节点断了：拨号超时 / 连接被拒 / 连接重置 / EOF → 上游节点或中间线路
- 节点到目标断了：TLS 握手失败 / DNS 失败 → 目标侧或被墙
- 加密隧道（VLESS / REALITY）只留连接级元数据，**看不到包体和字节数**，不要编造

## 1. 面板从哪进

| 项目 | 值 |
| --- | --- |
| 面板地址 | `http://<公网IP>:5080`（Docker 路线）或 `https://<公网IP>:5080`（原生路线，自动证书） |
| 数据目录 | `/opt/exitlink/data`（备份就备份它） |
| Docker 路线 | 程序 `/root/exitlink-app`，容器名 `exitlink`，镜像 `exitlink:base` |
| 原生路线 | 程序 `/opt/exitlink/current`，服务 `exitlink`，命令 `exitlink status / logs / update` |
| 账号 | 首次进入有初始化向导，创建管理员 |

常用服务器命令：

```bash
# Docker 部署
docker ps -a | grep exitlink
docker logs --tail 100 exitlink
docker restart exitlink

# 原生部署
exitlink status
exitlink logs
exitlink update          # 升级到 GitHub 最新 release

# 看端口（两种路线都是 5080）
ss -lntp | grep 5080
```

## 2. 页面地图

| 路由 | 页面 | 能做什么 |
| --- | --- | --- |
| `/` | 仪表盘 | 节点总数、在线连接、今日流量、最近告警 |
| `/ip-pool` | 出口节点 | 节点列表：地址端口、SOCKS 账号、协议、状态、剩余流量、到期、检测按钮、二维码、复制链接 |
| `/online` | 在线连接 | 当前在线客户端（源 IP、节点、目标、时长），可自动刷新 |
| `/traffic` | 流量 | 每节点每日上下行趋势 |
| `/ops` | 运维中心 | 节点运维（到期/配额/分组/限速/自动摘除）、订阅、审计、告警、AI 配置、代理日志采集开关 |
| `/ops/proxy-logs` | 代理日志 | 采集 + 主动探测的日志，按节点/事件/级别/客户端筛选，点行展开四段连接详情 |
| `/self-service/<token>` | 客户自助页 | 客户自己看余额、到期、在用节点 |
| `/settings` | 运行设置 | Reality 参数、入站端口、单端口模式、证书 |
| `/update` | 系统更新 | 面板版本、检查更新、升级 |

## 3. AI 助手的用法（面板内）

每个后台页面右下角都有「AI 助手」气泡（v1.9.2.1 起全站常驻；可拖动，1 分钟不动会缩到边上，点一下展开；切页不丢对话）：

- 整站问题直接问：「还有多少流量的节点有哪些？都多久到期？」「现在谁在线？」「最近一小时有什么报错？」
- 展开某条日志后问：「这条为什么断了？按四段日志给结论」，会自动带上这台机器、这个时间窗的上下文
- 启停节点、清零用量会先弹确认，确认后才执行，并在审计里留一条 `AI 助手` 记录
- 需要 AI 能力：运维中心 → AI 诊断，填 OpenAI 兼容的 `BaseUrl`（到 `/v1`）、模型名、API Key
- 模型不支持 function calling 时，面板会退化成「先摘一份站点摘要再问」的单轮模式

## 4. 排障剧本

### 4.1 客户说「连不上」

1. `/online` 看这个客户 IP 有没有在线 → 完全没有：先查账号/端口/协议对不对，再看节点是否被自动停用（到期 / 超额 / 上游连续失败）
2. `/ops/proxy-logs` 筛这个节点的「入站拒绝」「认证失败」→ 有就是客户配置错了
3. 有「建连成功」但没有后续流量 → 看同时间的「拨号超时 / 连接被拒 / 连接重置」
4. 点一次「立即探测一轮」，探测 TCP 就失败 → 节点本身挂了或被墙；TCP 通但 TLS 慢 → 上游 TLS 环节

### 4.2 客户说「很慢」

1. `/ops/proxy-logs` 筛「探测正常」，看 `TCP ms / TLS ms` 两个值
2. TLS 明显高于 TCP → 上游 TLS 握手慢（节点地区/线路质量）
3. 两者都正常但客户体感慢 → 看节点是否被限速（`RateLimitMbps`），再看目标站点本身
4. 跨运营商问题在服务器上测：`mtr -rw -c 50 <客户IP>`、`tcping`、`traceroute`

### 4.3 「昨天还能用，今天不行」

按顺序看：节点是否到期（`ExpiresAt`）→ 是否超额（`QuotaBytes` vs 用量）→ 是否被自动摘除（`AutoDisabledReason`）→ 上游账号是否过期（节点「检测」点一下）。

### 4.4 面板本身打不开

```bash
docker ps -a | grep exitlink          # 容器在不在、是不是 Restarting
docker logs --tail 200 exitlink       # 循环重启一般是 appsettings 的 Urls / 数据库路径
ss -lntp | grep 5080                  # 没监听就是进程没起来
```

## 5. 节点运维要点

- 到期：UTC 存库，面板显示北京时间；到期后巡检器自动停用，`ExpireGraceDays` 是宽限天数
- 配额：`QuotaBytes` 是上行+下行累计，超了自动停用；`ResetUsageAsync` 会清零并保留每日明细
- 自动摘除：`AutoRemoveOnFailure` 开启后上游连续失败达阈值就停用，只告警不动状态则关闭它
- 限速：`RateLimitMbps` 只生成 tc 脚本，容器里没有 NET_ADMIN，需要宿主机执行
- 改入站端口会让旧链接全部失效，改前提醒用户重新订阅

## 6. 订阅与客户交付

- 订阅格式：`base64`（v2rayN / 小火煎 / 圈X）、`plain`、`rocket`（Shadowrocket 写法）、`clash`（mihomo YAML）
- 订阅响应头会带 `upload / download / total / expire`，客户端能直接显示余额
- 客户自助页 `/self-service/<token>` 只给余额、到期、在用节点，不含入口密码
- 对外话术：不要说「IP 不行」，先从设备指纹、账号环境、客户端配置维度解释

## 7. 升级与备份

```bash
# 升级（Docker）
bash /root/exitlink-deploy.sh

# 升级（原生）
exitlink update

# 备份
tar czf /root/exitlink-$(date +%F).tgz /opt/exitlink/data
```

部署脚本参数：`--self-signed`（自签名证书）、`--loopback`（只监听 127.0.0.1，配合反代）、`--public=<IP>`（强制指定对外 IP）、`--package <本地包>`（离线安装）。

## 8. 给 AI 的执行约定

1. 只读操作（看状态、看日志、跑探测）直接做；写操作（启停节点、改配额/到期、改端口、升级）先说清影响再动手
2. 任何结论都要带时间点和依据（哪一行日志、哪个探测结果），不要凭经验断言
3. 涉及客户沟通的话术，先给「能直接发出去的一段话」，再给内部判断
4. 不确定的先查再答；查不到就说查不到，不要编数据
