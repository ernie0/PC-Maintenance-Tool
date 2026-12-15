; 遠端協助被控端安裝程式。請用 build-remote-agent.ps1 編譯，它會先跑測試、發佈被控端視窗程式再呼叫 ISCC。
; 裝在「要被遠端協助」的電腦上；控制端是電腦維護工具的「遠端協助」頁。
#ifndef PublishDir
  #error PublishDir must be supplied by build-remote-agent.ps1
#endif
#ifndef AppVersion
  #error AppVersion must be supplied by build-remote-agent.ps1
#endif

[Setup]
; 0.1.0 沒有指定 AppId（預設等於 AppName），沿用同一個值，已裝 0.1.0 的電腦才會就地升級、不會裝成兩套。
AppId=遠端協助 被控端
AppName=遠端協助 被控端
AppVersion={#AppVersion}
AppVerName=遠端協助 被控端 {#AppVersion}
AppPublisher=電腦維護工具
DefaultDirName={autopf}\RemoteAssistAgent
DefaultGroupName=遠端協助
DisableProgramGroupPage=yes
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0
OutputBaseFilename=PcMaintenance-RemoteAgent-Setup-{#AppVersion}
SetupIconFile=..\src\PcMaintenance.App\Assets\app.ico
UninstallDisplayIcon={app}\RemoteAssistAgent.exe
UninstallDisplayName=遠端協助 被控端
Compression=lzma2/max
SolidCompression=yes
; 被控端與系統服務各自內含同一份 .NET 執行環境；字典開到 256 MB 讓第二份幾乎不佔空間（安裝時解壓縮約需 256 MB 記憶體）。
LZMADictionarySize=262144
LZMANumFastBytes=273
WizardStyle=modern
CloseApplications=yes
VersionInfoVersion={#AppVersion}
VersionInfoProductName=遠端協助 被控端
VersionInfoDescription=電腦維護工具 遠端協助被控端安裝程式

[Languages]
Name: "chinesetraditional"; MessagesFile: "compiler:Languages\ChineseTraditional.isl"

[Tasks]
Name: "desktopicon"; Description: "建立桌面捷徑（方便同事需要協助時打開）"; GroupDescription: "捷徑："
; 無人值守：裝成系統服務，開機就在背景、沒有人在電腦前也能被連入。預設不勾，需要時再開。
Name: "unattendedservice"; Description: "開機自動啟動被控端（系統服務，無人值守連線用）"; GroupDescription: "無人值守："; Flags: unchecked

[InstallDelete]
; 0.1.0 是主控台版：啟動批次檔、讀我、主控台程式與它自帶的執行環境檔案，以及舊捷徑。
Type: files; Name: "{app}\啟動被控端.cmd"
Type: files; Name: "{app}\讀我-被控端.txt"
Type: files; Name: "{app}\remote-agent.*"
Type: files; Name: "{app}\*.dll"
Type: files; Name: "{app}\*.json"
Type: files; Name: "{group}\啟動遠端協助被控端.lnk"
Type: files; Name: "{group}\讀我.lnk"
Type: files; Name: "{autodesktop}\遠端協助被控端.lnk"

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "..\LICENSE"; DestDir: "{app}"; DestName: "LICENSE.txt"; Flags: ignoreversion
Source: "..\THIRD-PARTY-NOTICES.txt"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{group}\遠端協助（被控端）"; Filename: "{app}\RemoteAssistAgent.exe"
Name: "{group}\解除安裝遠端協助被控端"; Filename: "{uninstallexe}"
Name: "{autodesktop}\遠端協助（被控端）"; Filename: "{app}\RemoteAssistAgent.exe"; Tasks: desktopicon

[Run]
; 防火牆只放行這支程式：TCP 18010 接受連線、UDP 18011 回應區網搜尋。先刪掉 0.1.0 不限程式的舊規則。
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall delete rule name=PcMaintRemoteAssist"; Flags: runhidden
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall delete rule name=PcMaintRemoteAssist-TCP"; Flags: runhidden
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall delete rule name=PcMaintRemoteAssist-UDP"; Flags: runhidden
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall add rule name=PcMaintRemoteAssist-TCP dir=in action=allow protocol=TCP localport=18010 program=""{app}\RemoteAssistAgent.exe"""; Flags: runhidden
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall add rule name=PcMaintRemoteAssist-UDP dir=in action=allow protocol=UDP localport=18011 program=""{app}\RemoteAssistAgent.exe"""; Flags: runhidden
; 無人值守：安裝（註冊並啟動）系統服務，開機自動把被控端帶進使用中的桌面工作階段。只在勾選時執行。
Filename: "{app}\service\RemoteAssistAgentService.exe"; Parameters: "--install"; Flags: runhidden; Tasks: unattendedservice
; 以原本登入的使用者（一般權限）開啟，不用系統管理員身分執行被控端。
Filename: "{app}\RemoteAssistAgent.exe"; Description: "安裝完成後開啟遠端協助被控端"; Flags: postinstall nowait skipifsilent runasoriginaluser

[UninstallRun]
; 先移除系統服務（沒裝過也沒關係，--uninstall 會安靜結束），再關掉被控端程式。
Filename: "{app}\service\RemoteAssistAgentService.exe"; Parameters: "--uninstall"; Flags: runhidden; RunOnceId: "RemoveService"
Filename: "{sys}\taskkill.exe"; Parameters: "/f /im RemoteAssistAgentService.exe"; Flags: runhidden; RunOnceId: "StopService"
Filename: "{sys}\taskkill.exe"; Parameters: "/f /im RemoteAssistAgent.exe"; Flags: runhidden; RunOnceId: "StopAgent"
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall delete rule name=PcMaintRemoteAssist-TCP"; Flags: runhidden; RunOnceId: "RemoveTcpRule"
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall delete rule name=PcMaintRemoteAssist-UDP"; Flags: runhidden; RunOnceId: "RemoveUdpRule"
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall delete rule name=PcMaintRemoteAssist"; Flags: runhidden; RunOnceId: "RemoveOldRule"
