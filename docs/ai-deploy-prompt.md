# 交给 AI 代部署（复制整段发给豆包 / ChatGPT / Claude）

这条口令是给「有 SSH 权限的 AI」用的：它登录你的服务器，只跑一个脚本，装完把端口和验收结果报给你。
你只需要填三行服务器信息，其余不用改。

---

## 一、把这三行填好（只填自己的，别发给别人）

```
IP：1.2.3.4
SSH 端口：22
root 密码：********
```

## 二、把下面整段复制给 AI（连同上面三行）

```
帮我在这台服务器上部署 ExitLink 转发面板。你有 SSH 权限，请直接登录执行，不要只给我命令。

【服务器】
IP：<填在你的 IP>
SSH 端口：<22>
用户名：root
密码：<你的 root 密码>

【装什么】
ExitLink 转发面板定制版（自带 HTTP / HTTPS 转发协议）。一键部署脚本固定地址：
https://github.com/lkxkk7680-eng/exitlink2/releases/latest/download/exitlink-deploy.sh
必须用这个地址（lkxkk7680-eng/exitlink2）。这个地址永远指向最新正式版，不要自己拼版本号，
也不要换成别的仓库或别的安装包。

【只做这四步，不要自己发挥】
0) 登录后先原样执行并贴给我：cat /etc/os-release 和 ldd --version，
   再执行 ss -lntp | grep -E ':(5080|8080|8443|443)\s' 看端口是否被占。
1) 没有 curl 就先装：
   Debian / Ubuntu：apt-get update && apt-get install -y curl ca-certificates
   CentOS / RHEL / Alma / Rocky：yum install -y curl ca-certificates
   （分不清就按 /etc/os-release 里的 ID 判断，只装这一个包，别顺手升级系统）
2) curl -fL --retry 3 -o /root/exitlink-deploy.sh \
   https://github.com/lkxkk7680-eng/exitlink2/releases/latest/download/exitlink-deploy.sh
   下载完执行 head -1 /root/exitlink-deploy.sh 和 wc -c /root/exitlink-deploy.sh 贴给我，
   确认拿到的是脚本（第一行以 #! 开头，大小两万多字节）。
3) bash /root/exitlink-deploy.sh
   脚本会自己判断走原生 systemd 还是 Docker 方案，也会自己装缺的依赖、下载并校验程序包。
   不要把脚本拆开手动执行里面的步骤。

【硬性要求】
1. 先看第 0 步的系统信息。如果是 CentOS 7 / CentOS 8 / Ubuntu 20.04 / Rocky 8 / Alma 8 这类老系统，
   不要停、不要换成别的方式，继续跑第 3 步，脚本会自动改走 Docker 方案。
2. 只跑上面这几条命令。不要改 appsettings.json，不要手动 docker run，不要手动建目录，
   不要装别的版本，不要 apt upgrade / yum update 整机升级。
3. 不要改防火墙、iptables、firewalld、云安全组；不要重启服务器；不要动这台机器上已有的其他服务。
   第 0 步如果发现 5080 / 8080 / 8443 / 443 已被别的程序占用，立刻停下告诉我，别抢端口。
4. 任何一步报错：把最后 20 行输出原样贴给我，然后停下。不要反复重试，不要换别的方式硬装。
5. 全程不要把我给你的密码回显在聊天里，也不要把密码写进任何文件。

【装完必须验收，逐条贴结果】
a. 脚本最后那段「完成」信息全文（里面有面板地址和常用命令）
b. ss -lntp | grep -E '5080|8080'
c. cat /opt/exitlink/current/VERSION
   原生安装若没有这个路径，改跑：docker exec exitlink cat /opt/exitlink/current/VERSION
d. 原生安装再跑一次：exitlink status
   Docker 方案改跑：docker ps --filter name=exitlink --format '{{.Status}}'
e. 从服务器本机探一下面板是否在听：
   原生：curl -kI https://127.0.0.1:5080
   Docker：curl -I http://127.0.0.1:5080

【最后给我一份清单】
1. 面板完整地址（写清 http 还是 https、端口多少，我要能直接复制进浏览器）
2. 我需要在云控制台放行的端口列表（只列必须放行的，注明哪些千万别开）
3. 我打开浏览器后要点哪几步（登录、改密码、加节点、复制链接，按顺序写）
4. 面板是 http 还是 https；https 的证书是不是自签名。
   自签名时浏览器会提示「不安全」，这属于正常，要不要换正式证书我自己决定，你别替我改。
```

## 三、附：不想用 AI 时，自己敲这三条

任意发行版通用，不用管版本号，链接永远是最新正式版：

```bash
# 1) 缺 curl 才需要（Debian/Ubuntu 用 apt-get，CentOS 系用 yum）
apt-get update && apt-get install -y curl ca-certificates

# 2) 下载部署脚本
curl -fL --retry 3 -o /root/exitlink-deploy.sh \
https://github.com/lkxkk7680-eng/exitlink2/releases/latest/download/exitlink-deploy.sh

# 3) 一条命令装完（装完再跑一次就是升级）
bash /root/exitlink-deploy.sh
```

装完的面板地址：原生方案 `https://服务器公网IP:5080`（自签证书，浏览器提示不安全属正常），
Docker 方案 `http://服务器公网IP:5080`（配了证书参数才是 https）。

## 四、端口放行（云控制台安全组 + 系统防火墙）

| 端口 | 用途 | 要不要放行 |
| --- | --- | --- |
| 5080 | 面板 | 必须，且只对可信管理 IP |
| 80 | 自动签发证书校验 | 原生方案建议放行，否则证书签不下来退回自签名 |
| 443 | 证书校验备用 / HTTPS 入站 | 用到才放 |
| 8080 / 8443 | HTTP / HTTPS 入站协议 | 客户要用入站协议才放 |
| 10085 | 内部管理 API | 千万别对外放行 |
| 其他节点端口（如 5001、10086） | Xray 协议端口 | 按实际节点加 |

## 五、常见卡点

- **`curl: command not found`**：Debian 12 最小化镜像常不带 curl，按第一步装；装不上就换 `wget -O /root/exitlink-deploy.sh <同一个地址>`。
- **脚本下下来是 HTML**：说明链接拼错（版本号写错、仓库名写错），用 `latest` 那条固定地址。
- **5080 被占**：脚本会报错退出，先 `ss -lntp | grep 5080` 找到占用程序，别用 `--port` 乱改，否则客户链接和文档对不上。
- **装完打不开**：先 `ss -lntp | grep 5080` 确认在听，再确认云安全组放了 5080，最后确认访问的是公网 IP 而不是内网 IP。
