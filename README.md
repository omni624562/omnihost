# OmniHost

[![CI](https://github.com/omni624562/omnihost/actions/workflows/ci.yml/badge.svg)](https://github.com/omni624562/omnihost/actions/workflows/ci.yml)

Windows 上的遠端連線工具：把 VNC、Windows 遠端桌面（RDP）、SSH 終端機與 SFTP 檔案傳輸放在同一個分頁視窗裡。介面有繁體中文與 English。

*A tabbed remote client for Windows: VNC, Remote Desktop (RDP), SSH terminal and SFTP in one window. See [English](#english) below.*

![首頁：依群組排列的伺服器清單，磚上有顏色標籤與線上狀態](docs/home.png)

![SSH 終端機分頁，底部是主機狀態列](docs/ssh.png)

*畫面中的伺服器是示範用的假資料。*

## 下載

到 [Releases](https://github.com/omni624562/omnihost/releases/latest) 下載 `OmniHost.exe`，放在任何資料夾直接執行。

- 不需要安裝，也不需要另外安裝 .NET。
- 系統需求：64 位元的 Windows 10 或 11。SSH 終端機需要 Microsoft Edge WebView2 Runtime（Windows 11 已內建）。
- 執行檔沒有數位簽章，第一次執行時 Windows SmartScreen 可能會出現警告。

## 功能

- **連線類型：** VNC、RDP、SSH 終端機、SFTP 檔案傳輸（可以直接編輯遠端檔案）。
- **分頁：** 多個連線並排在分頁列，可以拆成獨立視窗、全螢幕，連線的功能在分頁的右鍵選單；分頁太多時有「所有分頁」清單。
- **快速連線：** 搜尋伺服器、切換分頁、重新開啟剛關掉的分頁，或輸入「帳號@主機」不儲存直接連線。
- **伺服器清單：** 磚或清單檢視、最近連線、群組、顏色標籤、備註、連線組合（一次打開好幾個分頁）、搜尋、線上狀態、多台共用登入帳號；清單每天自動備份，檔案損壞時用備份還原。
- **主機總覽：** 一次看所有 SSH 主機的 CPU、記憶體、最滿的磁碟與開機時間，並列出失敗的服務、需要重新開機的主機和可以更新的套件（標出安全性更新，只查詢、不會更新）；點磁碟看最近 30 天的用量、大約幾天後會滿和哪些資料夾佔空間，點服務看最近的記錄；「最近變化」把全部主機和上次查詢相比，列出重新開機、更新的套件、新的帳號與管理員、新開放的 port 和換過的容器，也指出哪一台和同一組的其他主機不一樣，記錄只存在這台電腦；點失敗的服務，會同時列出它失敗前 24 小時內的變化；列出 Docker 與 Podman 容器的狀態與記錄（只查詢）；提醒快到期的網站憑證；可以搜尋、依群組或只看要注意的，結果可以匯出成 CSV；可以定時更新，用量超過 90%、服務失敗、容器異常、憑證快到期或連不上時跳通知。
- **SSH：** 金鑰登入、跳板主機（不允許轉接時，可以改成在上面執行 ssh 登入）、指令片段（可以取名稱、分群組、加變數）、同步輸入到多個分頁、兩台主機左右並排、對多台主機執行同一個指令並比對結果（在分頁裡，執行中可以切到別的分頁）、終端機內容存成 Markdown、工作階段記錄（可以搜尋以前所有的記錄）、主機狀態列（CPU、記憶體、磁碟，可以每台分開設定）、斷線後接回原本的工作（主機要有 tmux）、標出 error 與 warning 等字；在終端機按右鍵有複製、貼上、搜尋、用 SFTP 開啟選取的路徑等功能。
- **SFTP：** 上傳下載（中斷後可以接續）、把檔案傳到多台主機、兩台主機之間直接傳檔（一樣可以接續）、左右對照兩個文字檔的內容、即時查看記錄檔（`tail -F`）、比較左右兩邊的資料夾（可以包含子資料夾，勾選後一次傳）、在遠端的子資料夾裡找檔案、直接編輯遠端檔案、修改權限、排序與篩選、常用路徑、記住左右兩邊的資料夾一起切換；傳檔會保留原本的修改時間。
- **外觀：** 淺色或深色，六種配色風格，終端機可以跟著換色，強調色與字型可以自選。
- **設定：** 分成「程式／連線／管理」三群，可以搜尋；常用的開關和工具在右上角齒輪的面板。
- **通知區選單：** 縮到通知區時，按右鍵可以切換開著的分頁或連線到其他主機，跟著程式的配色。
- **背景分頁提醒：** 沒在看的分頁連線中斷，或長時間的 SSH 指令執行完時，跳出 Windows 通知。
- **AI 助理（預設關閉）：** 在 SSH 終端機旁解釋選取的文字、寫出指令。可以用雲端的 Claude（自備 API 金鑰），或 Ollama 等地端模型。送出的是選取的文字、附上的檔案、問題和遠端的系統版本。勾選後 AI 可以自己執行查詢指令（固定清單，例如 `df`、`systemctl status`、`journalctl`）來找答案，結果也會送出；會更改東西的指令不會自動執行。對話可以匯出成 Markdown。
- **匯入：** `.rdp` 檔、OpenSSH 設定檔（`~/.ssh/config`）、PuTTY 儲存的工作階段，以及本程式匯出的伺服器清單。
- **連線記錄：** 什麼時候連過哪一台、連了多久、為什麼中斷。只存在這台電腦，保留最近 1,000 筆，可以關閉或清除。
- **匯出：** 伺服器清單、指令片段與連線組合存成一個檔案，可以用密碼加密（AES-256），加密時可以選擇包含已儲存的登入密碼；也可以包含外觀、字型和連線的開關，換電腦時一起帶過去。

## 快速鍵

| 按鍵 | 作用 |
|---|---|
| Ctrl+Shift+K | 快速連線面板 |
| Ctrl+Alt+1～9 | 跳到第幾個分頁（首頁是 1） |
| Ctrl+Alt+← / → | 切換分頁 |
| Ctrl+Alt+Enter | 全螢幕 |
| Ctrl+F | 搜尋伺服器（首頁） |
| Ctrl+Shift+F | 搜尋 SSH 終端機的內容，包含已經捲上去的 |

## 資料存在哪裡

- 設定與伺服器清單：`%APPDATA%\OmniHost`
- 密碼與 AI 的 API 金鑰：Windows 認證管理員，不會寫進設定檔。

## 從原始碼建置

需要 [.NET 10 SDK](https://dotnet.microsoft.com/download) 與 Windows。

```powershell
dotnet build -c Release
```

```powershell
pwsh tests\run.ps1
```

```powershell
pwsh publish.ps1
```

依序是：建置、跑自動測試（會短暫出現幾個測試視窗，使用隔離的設定資料夾）、產生免安裝的單一執行檔到 `dist\`。

## 使用的元件

- [SSH.NET](https://github.com/sshnet/SSH.NET)：SSH 與 SFTP
- [xterm.js](https://xtermjs.org/)：終端機畫面
- [Microsoft Edge WebView2](https://developer.microsoft.com/microsoft-edge/webview2/)：顯示終端機
- Windows 內建的遠端桌面元件：RDP

## 授權

尚未選定授權條款。在加入授權條款之前，著作權人保留所有權利。

## English

OmniHost puts VNC, Windows Remote Desktop (RDP), SSH terminal and SFTP file transfer into one tabbed window. The interface is available in Traditional Chinese and English.

- **Download:** get `OmniHost.exe` from [Releases](https://github.com/omni624562/omnihost/releases/latest) and run it. No installer and no separate .NET runtime needed. Requires 64-bit Windows 10 or 11; the SSH terminal needs the WebView2 Runtime (built into Windows 11). The executable is not code-signed, so SmartScreen may warn on first run.
- **Features:** tabs that can be detached or shown full screen; a quick-connect panel (Ctrl+Shift+K); server groups, colour tags, notes, connection sets that open several tabs at once, and shared sign-in accounts; daily backups of the server list; running a command on several hosts and comparing the results; an overview of CPU, memory, disks, failed services and pending package updates across SSH hosts, showing a 30-day trend and which folders fill a disk, or why a service failed, plus certificates about to expire and CSV export, with optional auto refresh and alerts; two hosts side by side in one tab; SFTP uploads to several hosts at once, direct resumable transfers between two hosts, folder comparison (including subfolders), remote file search, side-by-side file comparison and live log viewing; light or dark theme with a custom accent colour and fonts; SSH keys, jump hosts (including ones that do not allow forwarding), snippets, broadcast input, searchable session logs and a host status bar; an optional AI assistant for the SSH terminal (Claude with your own API key, or a local model such as Ollama; off by default); import from `.rdp` files, OpenSSH config and PuTTY.
- **Data:** settings live in `%APPDATA%\OmniHost`; passwords and AI API keys are kept in Windows Credential Manager.
- **Build:** .NET 10 SDK on Windows, then `dotnet build -c Release`.
- **License:** none chosen yet; all rights reserved until one is added.
