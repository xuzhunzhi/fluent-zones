# 发布与分发

产物都由 `package-all.cmd` 一次生成。公开渠道以 GitHub Releases 为主，MSIX 也可用于侧载或商店分发。

| 渠道 | 产物 | 说明 |
|---|---|---|
| **GitHub Releases** | 便携版 `.zip`、安装包 `Setup-x64.exe`、可选 `.msix` 侧载 | 可「以管理员身份运行」，安装包自带「Fluent Zones（管理员）」快捷方式 |
| **MSIX（可选）** | `.msix` | 普通权限（打包应用不能请求管理员）；商店分发时由商店负责签名、更新和卸载 |

> 打包（MSIX）应用以普通令牌运行，受 UIPI 限制动不了管理员窗口；
> 需要操作提权窗口的用户请使用 EXE / 便携版。

## 1. 本地构建

依赖：

- .NET 8 SDK（`build.cmd` 优先用 `%USERPROFILE%\.dotnet\dotnet.exe`）；
- Windows SDK 的 `makeappx.exe` / `signtool.exe`（Windows Kits\10\bin，脚本自动找最高版本）；
- Inno Setup 6：`winget install JRSoftware.InnoSetup`（安装到 `%LOCALAPPDATA%\Programs\Inno Setup 6`）。

命令：

```bat
package-all.cmd
:: 或者
powershell -ExecutionPolicy Bypass -File packaging\build-release.ps1
```

产物（`dist\`）：

| 文件 | 说明 |
|---|---|
| `fluent-zones-v<版本>-win-x64.zip` | 便携版：解压双击 `FluentZones.exe`，自包含 .NET 8 + Windows App SDK |
| `FluentZones-<版本>-Setup-x64.exe` | 安装包：装到 `%LOCALAPPDATA%\Programs\Fluent Zones`，不需要管理员 |
| `FluentZones-<版本>-x64.msix` | MSIX（未签名；侧载需自行签名，商店分发由商店重签） |

参数：

- `-Version 0.2.0`：覆盖版本号（默认取 `src/FluentZones.UI/FluentZones.UI.csproj` 的 `<Version>`）；
  预发布可写 `-Version 0.2.0-beta.1`：zip / Setup / About 页显示都用这串，MSIX 的包标识自动取数字部分 `0.2.0.0`；
- `-SkipPublish`：复用已经 publish 好的 `dist\FluentZones`；
- `-SkipMsix` / `-SkipInstall`：只出其中一部分；
- `-CertPath .\sign.pfx -CertPassword ***`：给 MSIX 签名。

> 版本号只在一处改：csproj。zip / exe / msix 文件名和 manifest 版本都会跟着走。
> 打 beta 时用 `-Version 0.2.0-beta.1` 覆盖；应用内“关于”读取 `AssemblyInformationalVersion`，
> 因此文件名、GitHub tag、软件里显示的版本三处会一致（MSIX 包标识仍是数字 `0.2.0.0`）。

## 2. GitHub Releases

> beta 发布时 tag 带 `-`（如 `v0.2.0-beta.1`），workflow 会自动标成 **Pre-release**。
> GitHub 仓库首页的 Releases 卡片和 `/releases/latest` 只显示稳定版；完整列表见
> [`/releases`](https://github.com/xuzhunzhi/fluent-zones/releases)。应用内「版本下载」也指向这个列表。

`.github/workflows/release.yml` 会在推送 `v*` tag（或手动触发）时：

1. `windows-latest` 上装 .NET 8 与 Inno Setup；
2. 跑 `packaging/build-release.ps1` 生成 zip + msix + setup；
3. 把三个文件挂到 Release（手动触发时只上传 artifacts）。

本地也可以直接 `package-all.cmd` 后手动上传 `dist\` 里的三个文件。

### 2.1 MSIX 侧载签名

未签名 MSIX 无法直接安装（会报 `0x80073D2C`，发布者不在未签名命名空间）；
自签证书如果没被信任，会报 `0x800B0109`（根证书不受信任）。做法：

```powershell
# 1) 建自签证书（Subject 必须等于 manifest 里的 Publisher，例如 CN=XuZhunzhi）
$cert = New-SelfSignedCertificate -Type CodeSigningCert -Subject "CN=XuZhunzhi" `
    -CertStoreLocation Cert:\LocalMachine\My -NotAfter (Get-Date).AddYears(3)

# 2) 导出 pfx（用来签名）和 cer（给用户装信任）
Export-PfxCertificate -Cert $cert -FilePath sign.pfx -Password (Read-Host -AsSecureString)
Export-Certificate   -Cert $cert -FilePath sign.cer

# 3) 签名（build-release.ps1 也可以带 -CertPath/-CertPassword 自动签）
powershell -File packaging\build-release.ps1 -CertPath sign.pfx -CertPassword ***
```

用户侧安装侧载包，需要先把 `sign.cer` 装进「本地计算机 → 受信任人」（管理员），
或者直接在**开发人员模式**下、且证书已受信任时安装。要在 GitHub 上正式分发，
建议购买代码签名证书（OV/EV），不要用自签。

CI 里签名：配 `MSIX_PFX_BASE64`、`MSIX_PFX_PASSWORD` 两个 secrets（workflow 已留好步骤）。

### 2.2 管理员权限模式

- **程序内开关**：「选项 → 启动 → 管理员模式启动」打开后，每次启动自动用 `runas` 重新拉起自己
  （UAC 被拒绝就按普通权限继续）；MSIX 打包版里这一项置灰不可用。
- **便携版**：右键 `FluentZones.exe` →「以管理员身份运行」；
- **安装版**：开始菜单里的「Fluent Zones（管理员）」快捷方式（用 RunAs 拉起主程序），
  普通启动时遇到提权窗口，程序也会提示「以管理员身份重启」；
- 开机启动写的是 `HKCU\...\Run`（普通权限）。若希望开机后就能操作管理员窗口，
  用「任务计划程序」建一个「使用最高权限运行」的登录任务，替代开机启动开关。

## 3. 许可证提醒（重要）

- **Inno Setup 6.5+ 改为商业授权模式**：非商业用途免费；用它构建、分发**收费**产品属于商业用途，
  需要购买商业许可证（一次性，永久）。编译时输出里的 `Non-commercial use only` 就是在提示这一点。
  可选做法：购买许可证，或改用免费商用的 NSIS / WiX 重做安装包脚本。
- MSIX 打包本身不涉及 Inno Setup 的授权；只有 EXE 安装包用到它。

## 4. 发布检查清单

- [ ] 稳定版改 `FluentZones.UI.csproj` 的 `<Version>`（例如 `0.2.0`）；beta 不改 csproj，打包时传 `-Version 0.2.0-beta.1`；
- [ ] 打包：`powershell -File packaging\build-release.ps1 -Version 0.2.0-beta.1`（或稳定版不带参数）；
- [ ] 确认 About 页显示的文件名版本与 `dist\` 产物一致；
- [ ] 更新 [README.md](../README.md) 的版本/功能说明；
- [ ] `package-all.cmd` 三件产物齐全（beta 也用同一个脚本 + `-Version`）；
- [ ] 便携版解压能启动、安装包能装能卸、`Ctrl+Alt+0` / 分区模式正常；
- [ ] 打 tag（稳定版 `v0.2.0`，beta `v0.2.0-beta.1`）推 GitHub，确认 Actions 产物与 Release 附件；带 `-` 的 tag 会自动标成 prerelease，完整列表仍可在 `/releases` 查看；
