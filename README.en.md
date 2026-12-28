<p align="right"><a href="README.md">简体中文</a> | English</p>

<div align="center">

<img src="Assets/app-1024.png" width="96" alt="SingBoxWinUI" />

# SingBoxWinUI

**A native, lightweight sing-box client built with Windows 11 Fluent Design and Mica material**

<br />

[![Latest Release](https://img.shields.io/github/v/release/Hoomarck/SingBoxWinUI?style=flat-square&label=release&color=238636)](https://github.com/Hoomarck/SingBoxWinUI/releases/latest)
[![Windows](https://img.shields.io/badge/Windows-10%20%2F%2011-0078D6?style=flat-square&logo=windows&logoColor=white)](#-download-and-installation)
[![.NET 8 / WinUI 3](https://img.shields.io/badge/.NET%208-WinUI%203-512BD4?style=flat-square&logo=dotnet&logoColor=white)](#)
[![License](https://img.shields.io/badge/License-MPL%202.0-238636?style=flat-square)](LICENSE)

<br />

<a href="https://github.com/Hoomarck/SingBoxWinUI/releases/latest">
  <img src="https://img.shields.io/badge/%F0%9F%93%A5%20Download%20latest-Releases-238636?style=for-the-badge" alt="Download latest release" />
</a>

**[📥 Download Latest Release (Releases)](https://github.com/Hoomarck/SingBoxWinUI/releases/latest)**

</div>

---

## 🖼 Screenshots

<div align="center">
<img src="Assets/screenshots/overview.png" width="880" alt="Overview" />
<br />
<sub><b>Overview</b>　One-tap start/stop · Traffic & expiry · Proxy mode · Exit IP & connectivity check</sub>
</div>

<table align="center">
  <tr valign="top">
    <td align="center" width="50%">
      <img src="Assets/screenshots/profiles.png" width="420" alt="Profiles" />
      <br />
      <sub><b>Profiles & Mixin</b>　Local import · Remote subscriptions · Pre/post Mixin editor</sub>
    </td>
  </tr>
</table>

---

## ✨ Highlights

- 🎨 **Native Fluent look**　Mica material with native WinUI 3 controls and system light/dark theme following.
- 💾 **Local & WebDAV backup and restore**　Package your configuration for local backup or to Jianguoyun (Nutstore) WebDAV, and restore it on a new machine in one click; shares configuration with the Android app **[SingboxMD](https://github.com/Hoomarck/SingBoxMD)** for seamless cross-platform syncing.

---

## 📦 Download and Installation

> 💡 **New users / first-time installation**
> Download **`SingBoxWinUI-Setup-v1.1.3-win-x64-with-core.exe`** — it bundles the `sing-box` core and full rule sets, so **just double-click to install and use**. You can optionally enable **auto-start on boot** and **desktop shortcut** during installation.

| Variant | Who it's for | Installer (recommended) | Portable archive |
| :--- | :--- | :--- | :--- |
| **with-core**<br>Full build with core | First-time users | `SingBoxWinUI-Setup-v1.1.3-win-x64-with-core.exe` | `SingBoxWinUI-v1.1.3-win-x64-with-core.7z` |
| **no-core**<br>Slim build without core | Updates only | `SingBoxWinUI-Setup-v1.1.3-win-x64-no-core.exe` | `SingBoxWinUI-v1.1.3-win-x64-no-core.7z` |

### Command-line installation (WinGet)

```powershell
winget install doubinanberwan.SingBoxWinUI
```

---

## 🚀 Quick Start

1. **Install and run**　Double-click the installer to finish installation, then open **SingBoxWinUI**.
2. **Import a profile**　Go to the **Profiles** tab, paste a subscription link and click **Import remote**, or click **Import local file** to choose a local config/subscription file.
3. **Turn on the switch**　Return to the **Overview** tab and toggle the switch at the top right; to route all traffic through it, turn on **System Proxy** or **TUN Mode**.

> TUN Mode requires administrator privileges; the app will automatically request elevation when you enable it.

---

## 📱 Mobile project (shared configuration)

- **[SingboxMD](https://github.com/Hoomarck/SingBoxMD)**　A native, lightweight Android sing-box client built with Material 3 Expressive. It shares configuration with SingBoxWinUI and supports syncing profiles, rules, and shared settings between Windows and Android via local backup archives or WebDAV.

---

## 📄 Disclaimer

This project is a **third-party graphical front-end** for [sing-box](https://github.com/SagerNet/sing-box) and is not affiliated with sing-box or SagerNet.

This repository **does not provide, bundle, or recommend** any proxy nodes, subscription services, or configuration data — please use your own profiles. Users are responsible for complying with the laws and regulations of their jurisdiction.
