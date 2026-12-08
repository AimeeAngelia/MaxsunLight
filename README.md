# MaxsunLight 铭瑄桌面灯控

[![Build & Release](https://github.com/AimeeAngelia/MaxsunLight/actions/workflows/build-release.yml/badge.svg)](https://github.com/AimeeAngelia/MaxsunLight/actions/workflows/build-release.yml)
[![Latest Release](https://img.shields.io/github/v/release/AimeeAngelia/MaxsunLight)](https://github.com/AimeeAngelia/MaxsunLight/releases)

轻量、零依赖的铭瑄（MAXSUN）主板与 RGB 内存桌面灯光控制中心，基于 `.NET 8` + `WPF` 构建，采用 Google Material Design 3 横屏桌面交互风格，无需管理员权限即可在开启 Windows 11 内存完整性（HVCI）的环境下直驱硬件灯光。

---

## 核心特性

- **直驱硬件与 HVCI 兼容（无需 UAC 提权）**
  - **主板 ARGB / 板载灯效**：原生用户态 `WinUSB` 直驱 `USB\VID_0CF2&PID_7750&MI_00`（ENE `6K7743 / 6K7750`），支持多通道独立灯珠映射与 `RBG / RGB / GRB / BGR` 字节序切换。
  - **DDR5 / DDR4 内存灯效**：非管理员 SMBus 直驱 `ENE 6K5830`（`AUDA0-E6K5-0101` V2 等），自动防掉线重连与 Direct Mode 刷新，支持镜像同步、串联接力、内存独立模式。
- **Google Material Design 3 横屏桌面界面（`1060×650`）**
  - 左侧导航栏（灯效控制、通道与校准、硬件同步、系统与设置），15 种灯效同屏卡片 + 右侧参数检查器。
  - 实时 20 颗主板灯珠 + 双条 8 颗内存条可视化预览。
- **15 种内置灯效与传感器联动**
  - 静态纯色、呼吸灯、彩虹光谱流光、双色渐变波浪、流水跑马灯、星辰闪烁等经典灯效。
  - **硬件温控/负载联动**：支持基于 `nvml.dll` 读取 NVIDIA GPU 温度/负载/显存、`GetSystemTimes` CPU 占用、内存占用，以及可选 `PawnIO` 读取 AMD Ryzen CPU 温度。
  - **音频频谱律动**：WASAPI 回环采样的 512 点 FFT（低/中/高频分段）与立体声峰值响应。
  - **屏幕流体氛围光（Ambilight）**：GDI `BitBlt` 四分区实时屏幕取色。
  - **键鼠输入响应式灯效**：基于 Win32 `WM_INPUT`（`RIDEV_INPUTSINK`）全局键盘/鼠标动作触发。
- **灯珠通道定位与正式软件生命周期**
  - 内置「通道灯珠数量定位向导」，快速标定不同 ARGB 通道真实灯珠数量。
  - 支持单实例唤醒、关闭最小化到系统托盘、配置原子持久化、开机静默自启（`--minimized`）及铭瑄官方灯控冲突防护（一键禁用/恢复 `MaxsunSync2` 开机项与服务）。

---

## 下载与使用

前往 [GitHub Releases](https://github.com/AimeeAngelia/MaxsunLight/releases) 或 [GitHub Actions 构建产物](https://github.com/AimeeAngelia/MaxsunLight/actions/workflows/build-release.yml) 下载以下两个**独立自包含版（无需预先安装 .NET 8 运行库）**：

| 版本 | 文件名 | 适用场景 |
| --- | --- | --- |
| **Setup 安装包** | `MaxsunLight-Setup-v*-win-x64.exe` | 正式安装到当前用户目录，支持自动创建桌面/开始菜单快捷方式、配置开机自启到托盘以及标准卸载 |
| **Portable 便携版** | `MaxsunLight-Portable-v*-win-x64.zip` | 绿色免安装，解压后双击 `MaxsunLight.exe` 即可运行（与 `MsIo64_ENE.dll` 置于同目录） |

> 提示：若电脑从未安装过 ENE Aura / 铭瑄官方 RGB HAL 内核驱动，内存 SMBus 控制需系统存在 `CTIAIO` 内核驱动；主板 `WinUSB` ARGB 控制为系统原生驱动，开箱即用。

---

## 命令行参数

| 参数 | 说明 |
| --- | --- |
| `--minimized` / `-m` | 启动后直接静默隐藏至系统托盘（用于开机自启） |
| `--self-test` | 执行启动与驱动自检并生成 `selftest.log` 后退出 |
| `--disable-maxsun-oem` | 提权停用铭瑄官方灯控开机任务、服务及自启设置 |
| `--restore-maxsun-oem` | 提权恢复铭瑄官方灯控服务与开机任务 |

---

## 本地构建

环境要求：`.NET 8 SDK`（Windows x64）、可选 `Inno Setup 6`（构建安装程序）。

```powershell
# 编译 Release 版本
dotnet build MaxsunLight.csproj -c Release

# 发布免安装单文件自包含版本
dotnet publish MaxsunLight.csproj -c Release -r win-x64 `
  --self-contained true `
  -p:PublishSingleFile=true `
  -p:IncludeNativeLibrariesForSelfExtract=true `
  -p:EnableCompressionInSingleFile=true `
  -p:DebugType=None `
  -p:DebugSymbols=false `
  -o publish

# 使用 Inno Setup 6 编译 Setup 安装包
& "C:\Program Files (x86)\Inno Setup 6\ISCC.exe" "/DMyAppVersion=2.0.0" "/DPublishDir=..\publish" "installer\MaxsunLight.iss"
```

## License

[MIT License](LICENSE)
