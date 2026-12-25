# ExitLink

[中文](README.md) · [Architecture & releases](docs/architecture.md)

ExitLink is a single-admin Xray panel with a Chinese interface. Add a SOCKS5 upstream or use a direct connection, then copy VLESS-REALITY, VMess or SOCKS5 client links. ExitLink runs Xray as a child process. No Docker, external database or separate Xray service is required.

## Install

Use Linux x86_64 or ARM64 with glibc and systemd, such as Debian 12, Ubuntu 22.04 or later. Packages include the .NET runtime and Xray, so .NET does not need to be installed. The installer checks the host first and installs missing components such as curl, CA certificates, OpenSSL and libstdc++ with apt, dnf/yum or zypper. On hosts with an old glibc, such as CentOS 7, it stops before switching versions and leaves the running version untouched. Obtain the installer, archives and checksums from a trusted source and review the script before running it as root.

```bash
# Install from a GitHub release: substitute the repository.
# Append a tag such as v1.0.0, or omit it to install the latest non-prerelease version.
# Without curl, download the same URL with wget -O install.sh.
curl -fsSLO https://github.com/OWNER/REPO/releases/latest/download/install.sh
sudo bash install.sh OWNER/REPO

# Local archive with its matching .sha256 file
sudo bash install.sh --local ./artifacts
```

After installation, manage the service with `sudo exitlink`. See Maintenance.

Both fresh installs and upgrades serve **`https://PUBLIC_IPV4:5080`** without an SSH tunnel. Restrict TCP 5080 to trusted administrator IPs in both the cloud security group and the host firewall. **Keep Xray management port 10085 private.** The installer does not open firewall ports. It checks local interfaces, then tries ipify if needed. Verify the inbound IP and port forwarding behind NAT.

**Even existing loopback deployments will become public.** Back up before upgrading and verify that the existing administrator password is strong. For private deployments use `--loopback` on every install and upgrade instead of `exitlink update`. Public mode binds all IPv4 interfaces. The detected address is used for display and certificate generation, not access control; override it with `--public=IPv4` behind NAT. Choose one:

```bash
sudo bash install.sh --local .             # public, automatic IPv4 detection
sudo bash install.sh --loopback --local .  # loopback only
```

**HTTP redirects:** In public mode, `http://PUBLIC_IPV4:5080/` redirects to `https://PUBLIC_IPV4:5080/`, preserving the path and query. `http://PUBLIC_IPV4/` also works if TCP 80 is free and reachable. A service or Xray inbound using port 80 does not affect redirects on 5080. Plain HTTP never handles logins or form submissions. Use HTTPS directly for sensitive information. Loopback mode does not listen on 80.

**Public HTTPS:** the default installation accepts the [Let's Encrypt subscriber agreement](https://letsencrypt.org/repository/) and publishes the public IP in certificate transparency logs. Issuance and renewal share the redirect listener on **TCP 80** (HTTP-01). Only a local bind conflict or an Xray reservation on 80 switches validation to a temporary **TCP 443** listener (TLS-ALPN-01). Allow inbound access to the selected port; a firewall blocking 80 does not trigger fallback. A 443 inbound reserved for Xray is skipped even during restart. Neither listener takes over existing services. The panel stays on 5080. DNS and outbound HTTPS are required. No domain or separate ACME client is needed. To opt out, run `sudo bash install.sh --self-signed --local .` on every install and upgrade. Loopback mode never requests a certificate.

The service checks the IP and cached certificate on startup, then checks hourly and renews within 72 hours of expiry. Certificates are swapped without restarting Xray. Check `sudo exitlink cert status`. Failures keep the current valid certificate, retrying after 30 minutes with backoff up to four hours. Check ports 80/443, firewall and NAT, then run `sudo exitlink cert retry` for an early check. Automatic detection refreshes the address on service restart.

If no valid public certificate is available, wait for issuance or verify the self-signed fallback fingerprint in a trusted terminal before entering credentials: `sudo openssl x509 -in /opt/exitlink/data/panel.crt -noout -fingerprint -sha256`. This fingerprint does not apply to the public CA certificate. Never share `panel.pfx`, `panel-acme.pem` or `acme-account.pem`. For loopback mode, run `ssh -N -L 5080:127.0.0.1:5080 user@server` locally and open `https://127.0.0.1:5080`.

## First run

1. Open the installer's `/setup` URL. No setup passcode is required. If the installer sees a public SSH client IPv4 address, a direct browser connection from that IP can set up the administrator within 15 minutes, until restart. **Other users sharing that IP may also qualify. Use a trusted network and finish immediately.** Otherwise (including when sudo strips the SSH environment) use the private link printed in the terminal or run `sudo exitlink setup-url`. Keep the link secret; it grants access until restart or completion. Direct local HTTPS works in loopback mode.
2. Choose an administrator name and a strong password (at least 12 characters in public mode, 6 in loopback mode). After verification the server queries ipify or icanhazip in the background to prefill the public IP. Check the result, especially behind NAT or a proxy. You can use a hostname pointing directly at this server without a scheme, port, path or CDN proxy.
3. VLESS-REALITY (443), VMess (10086) and SOCKS5 (5001) are all selected by default. Uncheck any you don't need, keeping at least one enabled. These settings apply to all nodes. Ports must be distinct.
4. For VLESS, generate REALITY keys or enter a private key. ExitLink generates a random Short ID. The first time you reach the REALITY step, the server automatically checks Apple, Cloudflare and Amazon in parallel. It fills in the target and Server Names using the fastest site with a valid certificate, TLS 1.3 and HTTP/2. Click 自动检测 to retry or pick a site yourself. Failed detection leaves both fields unchanged. For manual entry, use a reachable `hostname:443` target and put that hostname first in Server Names.
5. Setup creates a local direct node by default. Uncheck this option if you don't need one. Confirm to sign in and close setup permanently. Open **出口节点** to add upstreams and copy client links. Click the QR icon next to the protocols, choose a protocol and scan with a compatible mobile client. QR codes contain credentials; keep them private.

**SOCKS5 inbound authentication reuses the upstream username and password. The link contains both.** Share only with trusted recipients and use SOCKS5 over a trusted network or an encrypted tunnel. Active usernames must be unique when SOCKS5 is enabled. Direct nodes use their UUID and a random password.

## Operation

- Import one upstream per line: `host port user password`, `host:port:user:password` or `socks://user:password@host:port#remark`. Links also accept `socks5://`. The remark is optional. Credentials and remarks support percent encoding. Duplicates by host, port and username are skipped.
- Node changes are applied via gRPC. Online connections are grouped by source IP. Node counters reset when the core restarts. The Traffic page keeps up to 14 days of daily usage in memory and resets when the panel restarts.
- Changing only the public address does not restart Xray. Protocol, port, REALITY and template changes trigger validation and restart. If startup fails, ExitLink attempts to restore the previous configuration. Restarts interrupt connections. Share updated VLESS links after rotating keys.

## Maintenance

### Panel updates

GitHub Release installations check for a newer stable `vX.Y.Z` at startup and every six hours. Click the version notice in the top bar or open **系统更新** to check manually or read release notes. **Checks never install or restart anything.** Local packages and source builds do not check online.

Back up your data first. Select the offered version and confirm the restart when convenient. Web upgrades preserve loopback/public binding, IP selection and certificate mode. All proxy connections will drop during the restart. The progress page returns automatically. On failure, check `sudo journalctl -u 'exitlink-update@*'` and `sudo exitlink logs`. Executable rollback does not restore the database.

Older installations need a one-time upgrade with the new GitHub release installer to enable this feature. Pass your existing `--loopback`, `--self-signed` or `--public=IPv4` options as applicable.

### Command line

The installer creates the `exitlink` management command. Run `sudo exitlink` for a menu, or pass a subcommand:

```bash
sudo exitlink status            # version, service and setup state
sudo exitlink logs -f           # follow the log; Ctrl+C to stop
sudo exitlink restart           # interrupts all proxy connections
sudo exitlink reset-password    # reset the administrator password
sudo exitlink setup-url         # show the private setup link or panel address
sudo exitlink update            # upgrade to the latest release, or pass vX.Y.Z
sudo exitlink uninstall         # keeps data; add --purge to delete data and the exitlink user
```

The password reset prompts for the new password. Never pass it as an argument. All previous sessions become invalid, and open pages sign out within a minute.

Before upgrading, run `sudo exitlink stop` and back up all of `/opt/exitlink/data`, including the database, keys, certificate and runtime configuration. Preserve ownership and permissions. Treat logs, links and backups as sensitive. `exitlink update` runs the installer of the target release, keeps the data directory and switches back to the previous executable if the new one does not become ready. Only the current and previous releases are kept in `/opt/exitlink/releases`. Rolling back the executable does not restore the database. To upgrade a host installed from a local package, run the new `install.sh --local`.

`exitlink` is installed in `/usr/local/bin`. If sudo cannot find it because of `secure_path`, run `sudo /usr/local/bin/exitlink`.

### Network checks and optional BBR

```bash
exitlink network                # read-only: CPU, RAM, TCP algorithms, qdiscs and conntrack usage
sudo exitlink network bbr       # save the previous algorithm and set the host TCP default to BBR
sudo exitlink network restore   # undo the BBR setting made by ExitLink
```

Installation and upgrades do not tune the host. Check during peak traffic. Without `tc`, only the default qdisc is shown. These commands do not replace queues, enlarge conntrack tables or TCP buffers, or start a background service. **BBR neither caps node bandwidth nor affects UDP.**

Enabling BBR requires kernel support and permission to change sysctls. It affects the whole host without restarting the service. Existing connections and listeners may keep the old algorithm. If needed, recreate listeners with `sudo exitlink restart` during a maintenance window; this disconnects clients.

The setting and previous value are stored in `/etc/sysctl.d/90-exitlink-bbr.conf`. ExitLink does not take ownership of pre-existing BBR. Other boot settings may override this file; check `exitlink network` after reboot. If the live algorithm has since changed, restore only removes the ExitLink file. Manually edited files are never overwritten or removed. **Uninstall keeps host settings**; run `network restore` before uninstalling to revert them.

## Run from source

Install the .NET 10 SDK. From the repository root on Linux:

```bash
bash scripts/fetch-xray.sh  # requires unzip
export XRAY_TEST_BINARY="$PWD/tools/xray/xray"
dotnet test
dotnet dev-certs https --trust
dotnet run --project src/ExitLink.Web
```

Alternatively set `Xray__BinaryPath` to an existing executable. On Windows the default is `tools/xray/xray.exe`. Do not start a separate instance. Development data defaults to `data/` in the repository. Run `dotnet run --project src/ExitLink.Web -- reset-password` to reset the password.

## License

ExitLink code: [MIT](LICENSE). Xray and related protocol definitions: [MPL-2.0](LICENSES/MPL-2.0.txt). See [third-party notices](THIRD_PARTY_NOTICES.md).
