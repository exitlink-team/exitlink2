# Component and third-party notices

## ExitLink commercial account verification and policy

Linux releases include `ExitLink.Commercial.Policy.dll` as a binary-only runtime dependency separate from the MIT-licensed source code. It implements account verification and inventory decisions. When a verification credential is present, Quick import sends new upstream SOCKS usernames directly to `https://admin.quanqiudaili.com/externalapi/tool/account_verify`. To disable this, set `IpEntryService__AccountVerificationEnabled=false` and restart. Only credentials approved for redistribution may be included in client releases. The DLL and `ExitLink.Commercial.Policy.dll.sha256` ship at the archive root. The default source build does not use this component.

## Third-party software and data

ExitLink runs [XTLS/Xray-core](https://github.com/XTLS/Xray-core) as a separate process. Its code and the vendored protocol definitions are subject to the [Mozilla Public License, v. 2.0](LICENSES/MPL-2.0.txt), not the ExitLink license. Copyright and attribution remain with the original authors.

- Linux builds download the **v26.6.27** release, verify SHA-256, and redistribute the unmodified `xray` executable. [Corresponding upstream source](https://github.com/XTLS/Xray-core/tree/v26.6.27) · [Release files](https://github.com/XTLS/Xray-core/releases/tag/v26.6.27).
- `src/ExitLink.Grpc.Xray/Protos/` contains the protocol sources used to generate C# clients, including local changes. Linux packages include these sources under `LICENSES/Xray-Protos`.
- If the MPL text is missing, a copy is available at https://www.mozilla.org/MPL/2.0/.

Automated panel certificate enrollment uses [Certes 4.1.0](https://github.com/fszlin/certes) ([MIT](LICENSES/Certes.txt)) and BouncyCastle.Cryptography (license included in the Linux archives).

Client QR codes are generated locally with [QRCoder 1.10.0](https://github.com/Shane32/QRCoder) (MIT, license included in the Linux archives).

Self-contained packages also include the .NET runtime. Retain its licenses and notices. NuGet dependencies retain their respective licenses; see the project files and `ExitLink.Web.deps.json` for the resolved components, including ASP.NET Core, Entity Framework Core, SQLite, MudBlazor, Serilog, Google.Protobuf and gRPC.

The offline country index (`server-country.gz`) is a compressed conversion of
[sapics/ip-location-db server-country](https://github.com/sapics/ip-location-db/tree/main/server-country),
released under [PDDL 1.0](https://opendatacommons.org/licenses/pddl/1-0/).
Source: `server-country.csv`, 2026-12-22, GitHub release asset `919158536`, SHA-256
`d7278b982055aff662235a47044d57646bc75c3387322afab6425c5fa0dc0326`.
Rebuild with `scripts/build-country-db.py` using the CSV and its verified SHA-256.
