<p align="center">
  <img src="src/ExitLink.Web/wwwroot/mark.svg" width="72" height="72" alt="">
</p>
<h1 align="center">ExitLink</h1>
<p align="center"><strong>A self-hosted Xray control panel for managing network exits</strong></p>
<p align="center">
  <a href="README.md">简体中文</a> ·
  <a href="https://github.com/exitlink-team/exitlink2/releases">Releases</a> ·
  <a href="#quick-start">Quick start</a> ·
  <a href="docs/architecture.md">Architecture &amp; builds</a> ·
  <a href="https://github.com/exitlink-team/exitlink2/issues">Issues</a>
</p>

ExitLink lets a single Linux server offer multiple network exits on a shared set of inbound ports. Route traffic directly through the server or through existing SOCKS5 upstreams, then generate client links and QR codes for each exit.

For example, a direct node and a SOCKS5-backed node can both accept VLESS connections on port `443`. Clients switch exits by switching profiles. You do not need to open a new port for every node.

ExitLink runs as a single instance with one administrator and a Chinese-language interface. It manages Xray as a child process and stores configuration in SQLite. Linux packages include the .NET runtime and Xray. No Docker, external database or separate Xray service is required.

## Features

| Area | Capabilities |
| --- | --- |
| Exit nodes | Add, edit, enable and disable nodes. Import SOCKS5 upstreams in batches and skip duplicates. |
| Client profiles | Copy links in bulk by protocol or scan locally generated QR codes for VLESS + REALITY, VMess and SOCKS5. |
| Configuration | Apply node changes incrementally over gRPC. For listener or REALITY changes, validate the configuration before restarting Xray and attempt to restore the previous configuration on failure. |
| Connections and traffic | Group active connections by source IP, identify the exit in use and inspect per-node counters and daily usage for up to 14 days. |
| Operations | Renew panel certificates automatically, manage the service from the command line and approve upgrades in the panel. |

## Quick start

**Requirements:** Linux x86_64 or ARM64 with glibc and systemd, such as Debian 12, Ubuntu 22.04 or later. Installation requires root privileges. These commands install the latest stable release. See the [release notes](https://github.com/exitlink-team/exitlink2/releases) for features available in each version.

**Recommended hosting provider:** [NodeMach](https://www.nodemach.com/welcome?vcd=c54619a9)

> [!IMPORTANT]
> A fresh installation requires no setup token. **The first person to complete setup becomes the sole administrator.** Restrict access to the management port before installation or use loopback mode. The installer does not open firewall ports.

### 1. Download the installer

```bash
curl -fsSL -o install.sh https://github.com/exitlink-team/exitlink2/releases/latest/download/install.sh
```

Review `install.sh` before running it. The installer detects the CPU architecture, checks system dependencies and verifies the package SHA-256 checksum. A checksum detects download corruption but does not authenticate the publisher.

### 2. Choose how to access the panel

Choose **one** of the following modes. The panel binding is independent of the inbound ports used by clients.

**Loopback only** keeps the panel off the public network. Use SSH to reach it from your computer.

```bash
# On the server
sudo bash install.sh --loopback exitlink-team/exitlink2
```

```bash
# On your computer, replace user@server with your SSH login and keep the session open
ssh -N -L 5080:127.0.0.1:5080 user@server
```

Open `https://127.0.0.1:5080`. This mode uses a self-signed certificate. Verify its fingerprint as described below.

**Public HTTPS (installer default)** binds the panel to all IPv4 interfaces. First restrict TCP `5080` to trusted administrator IPs in both the cloud security group and the host firewall. By default, the installer requests a Let's Encrypt certificate. This accepts the [subscriber agreement](https://letsencrypt.org/repository/) and makes the public IP visible in certificate transparency logs. To opt out, add `--self-signed` before the repository name.

```bash
sudo bash install.sh exitlink-team/exitlink2
```

Open the `https://PUBLIC_IPV4:5080` address printed by the installer. Automatic certificate issuance normally requires public access to TCP `80`. **Keep Xray management port `10085` private.**

<details>
<summary>Verify a self-signed certificate or troubleshoot public HTTPS</summary>

If your browser warns that the certificate is untrusted, wait for a public certificate or run the following command in a trusted terminal on the server. Compare the SHA-256 fingerprint with the one shown by your browser. Do not enter credentials if they differ.

```bash
sudo openssl x509 -in /opt/exitlink/data/panel.crt -noout -fingerprint -sha256
```

This fingerprint applies only to the self-signed certificate. Public certificate issuance and renewal require DNS resolution and outbound HTTPS:

- HTTP-01 validation uses TCP `80`. Only a local port conflict or an Xray reservation on `80` triggers a temporary TLS-ALPN-01 listener on TCP `443`. A firewall blocking `80` does not trigger fallback. A `443` port reserved for Xray is never used for validation.
- Public mode redirects plain HTTP page requests on `5080` and, when available, `80` to HTTPS. Sign in over HTTPS directly. Never submit credentials over HTTP.
- The service checks certificates at startup and hourly, renewing within 72 hours of expiry and switching certificates without a restart. Failures leave a valid certificate in place. Retries start after 30 minutes and back off to four hours.
- Run `sudo exitlink cert status` to check progress. After fixing port conflicts, NAT or firewall rules, use `sudo exitlink cert retry` to request an early check without restarting Xray.

</details>

<details>
<summary>Install a specific version, set a public IP behind NAT or use a local package</summary>

The installer checks local interfaces and queries ipify for the public IPv4 address if necessary. Automatic detection runs again on restart. Behind NAT, verify the public address and port forwarding. `--public=IPv4` sets the advertised address and certificate identity, not an access restriction.

The examples below are alternatives. Substitute the desired release tag or address. Place installer options before the repository name or `--local`.

```bash
# Pin a stable tag, using the installer from that release
sudo bash install.sh --loopback exitlink-team/exitlink2 vX.Y.Z

# Specify the public IPv4 address and use a self-signed certificate
sudo bash install.sh --self-signed --public=192.0.2.10 exitlink-team/exitlink2

# Supply the correct architecture's .tar.gz and matching .tar.gz.sha256 files
sudo bash install.sh --loopback --local ./artifacts
```

The installer attempts to install missing dependencies using apt, dnf/yum or zypper. Incompatible runtime libraries such as an outdated glibc cause installation to stop before the existing service is shut down. Local installations do not register a GitHub update source.

</details>

### 3. Create your first exit node

1. **Create the administrator account.** The setup wizard opens automatically. The minimum password length is six characters. Use a long, randomly generated password.
2. **Confirm the server address.** Enter the client-facing IP or a hostname pointing directly to this server, without a scheme, port or path. The wizard queries ipify or icanhazip to prefill the address. Verify it behind NAT.
3. **Choose inbound protocols.** The defaults are VLESS + REALITY on `443`, VMess on `10086` and SOCKS5 on `5001`. Keep at least one enabled and use distinct ports. Allow client access only to the ports you enable.
4. **Configure REALITY.** For VLESS, generate keys or import a private key. Use automatic target detection or specify a reachable `hostname:443` target and put that hostname first in Server Names.
5. **Connect a client.** Keep the default direct node, finish setup and open **出口节点** (Exit nodes). Copy the link or scan the QR code. If you already have SOCKS5 upstreams, skip the direct node and use **快捷导入** (Quick import) instead.

> [!WARNING]
> Links and QR codes contain credentials. For SOCKS5-backed nodes, SOCKS5 inbound access reuses the upstream username and password. These credentials are visible in the panel. Do not post links, QR codes or unredacted screenshots. Use SOCKS5 on a trusted network or through an encrypted tunnel because SOCKS5 itself does not encrypt traffic.

## Nodes and networking

**Exit country:** To enable IPinfo Lite, set the panel service environment variable `IpInfo__Token` to your own IPinfo token and restart the service. The panel sends only public exit IPs, requests only the two-letter country code and caches it in memory for 24 hours. It skips hostnames and private addresses. Without a token or if a lookup fails, it uses the bundled offline index. Keep tokens out of the repository and release packages.

**Before importing:** When verification is enabled, Verify and import sends new upstream SOCKS usernames over HTTPS directly to the provider, without an ExitLink relay. It does not send upstream addresses, ports, passwords or remarks. Confirm that you may share those usernames first.

<details>
<summary>Bulk import formats and account verification</summary>

Enter one upstream per line using an IP or hostname. The following examples show the accepted formats:

```text
proxy-a.example.org 1080 userA passwordA
proxy-b.example.org:1080:userB:passwordB
socks5://userC:passwordC@proxy-c.example.org:1080#example
```

Links may also use `socks://`. Remarks are optional. Usernames, passwords and remarks support percent encoding. Imports skip duplicates with the same host, port and username. When SOCKS5 inbound access is enabled, active usernames must be unique. Direct nodes use a UUID and a random password.

The default source build has no external verifier. Packaged clients use `ExitLink.Commercial.Policy.dll` to contact `https://admin.quanqiudaili.com/externalapi/tool/account_verify` directly. No activation or host binding is required. A provider-approved distribution credential can be included at packaging time. Without a valid credential verification is skipped. Set `IpEntryService__AccountVerifyCredentialFile` to an absolute local override path, or `IpEntryService__AccountVerificationEnabled=false` to disable verification, then restart. Never ship privileged credentials: customers can recover a credential that their own installation decrypts. Rotation requires an updated credential or package.

Verification runs only during Quick import. Each batch contains up to 100 distinct usernames, split by encoded length. The local limit is ten attempts per panel per rolling minute including retries; the supplier may impose a shared quota. Temporary network failures and selected 5xx errors get at most one retry within a five-second total budget. Throttling and authentication failures suspend subsequent calls without losing completed batches. Both IP and hostname upstreams are checked by username. Only explicit per-account results count as evidence. Unsupported usernames (such as those containing commas), missing results, throttling, timeouts and failures leave the classification unknown without blocking imports or retrying automatically. Verification does not check passwords or node availability.

</details>

<details>
<summary>Traffic counters, configuration changes and BBR</summary>

Node counters reset when Xray restarts. The Traffic page keeps up to 14 days of daily usage in memory. Restarting the panel clears this history. Do not rely on these statistics for billing.

Changing only the advertised address does not restart Xray or modify links already distributed. Reissue VLESS links after rotating REALITY keys. Changes to inbound protocols, ports, REALITY or the startup template restart Xray and interrupt existing connections.

Installation and upgrades do not enable BBR. On supported kernels, `sudo exitlink network bbr` sets the default TCP congestion control algorithm for the entire host. Use `sudo exitlink network restore` to revert the change. BBR does not affect UDP. Existing connections and listeners may keep the previous algorithm.

Settings are saved in `/etc/sysctl.d/90-exitlink-bbr.conf`. ExitLink does not take over existing BBR settings or overwrite manually edited files. Uninstalling preserves host settings, so run `network restore` first if you want to revert them.

</details>

## Operations

Run `sudo exitlink` for the interactive menu or use the commands below. If `sudo` cannot find the command, use `/usr/local/bin/exitlink`.

| Command | Purpose |
| --- | --- |
| `sudo exitlink status` | Check the version, service and setup state |
| `sudo exitlink setup-url` | Display the panel address |
| `sudo exitlink logs -f` | Follow logs until you press `Ctrl+C` |
| `sudo exitlink network` | Inspect TCP congestion control, network queues and connection tracking |
| `sudo exitlink cert status` | Check the public certificate and its expiry date |
| `sudo exitlink reset-password` | Reset the administrator password interactively and invalidate prior sessions |
| `sudo exitlink restart` | Restart the panel and Xray, disconnecting clients |
| `sudo exitlink uninstall` | Remove the program and keep data; adding `--purge` also deletes data and the service user |

### Backups and upgrades

GitHub Release installations check for newer stable versions at startup and every six hours. **Checks never install updates or restart the service.** Local packages and source builds do not check for updates online.

1. **Back up.** In a maintenance window, run `sudo exitlink stop`, copy all of `/opt/exitlink/data` while preserving ownership and permissions, then run `sudo exitlink start`. Protect the backup as it contains the database, private keys and certificates.
2. **Upgrade.** Review the release notes in **系统更新** (System update) and confirm the restart. Panel upgrades preserve access mode, IP selection and certificate settings. The restart disconnects all active clients.
3. **Verify.** Run `sudo exitlink status` and `sudo exitlink network`. If the new version fails its readiness check, the installer attempts to switch back to the previous executable. **This does not restore the database.** Check `sudo journalctl -u 'exitlink-update@*'` and `sudo exitlink logs` for details.

The CLI command `sudo exitlink update` installs the latest stable version or an optional tag, but uses the public defaults. For loopback, fixed-IP or self-signed deployments, use the panel or pass the original options to the target release's installer. Older versions without the update component need a one-time upgrade using the GitHub installer. For local packages, use the new installer with `--local`.

## Development and contributions

On Linux, install the .NET 10 SDK, Bash, curl and unzip. From the repository root, run:

```bash
bash scripts/fetch-xray.sh
export XRAY_TEST_BINARY="$PWD/tools/xray/xray"
dotnet test -c Release
dotnet dev-certs https --trust
dotnet run --project src/ExitLink.Web
```

Development data defaults to `data/`. Set `Xray__BinaryPath` to use an existing Xray executable. The Windows default is `tools/xray/xray.exe`. Do not start a separate Xray instance. To reset the administrator password in development, run `dotnet run --project src/ExitLink.Web -- reset-password`.

[Issues](https://github.com/exitlink-team/exitlink2/issues) and pull requests are welcome. Include the version, OS, architecture, reproduction steps and redacted logs in bug reports. Read the [architecture and build guide](docs/architecture.md) and run the relevant tests before submitting changes. Never upload databases, private keys, node credentials or real deployment addresses.

## License

ExitLink's open-source code is licensed under the [MIT License](LICENSE). Linux releases use a separate commercial runtime component `ExitLink.Commercial.Policy.dll` for account verification and classification and include its SHA-256 checksum. The default source build does not require it.

Xray and the related protocol definitions are distributed under [MPL-2.0](LICENSES/MPL-2.0.txt). See [third-party notices](THIRD_PARTY_NOTICES.md) for other dependencies and data sources.
