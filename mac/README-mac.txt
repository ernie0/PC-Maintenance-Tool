電腦維護工具（Mac 版）

支援：macOS 13 Ventura 以上。Apple 晶片（M1～M4）用 arm64 版，Intel Mac 用 x64 版。
「關於這台 Mac」寫「晶片 Apple M…」的是 Apple 晶片；寫「處理器 Intel…」的是 Intel。

安裝
1. 解壓縮後，把「電腦維護工具」拖到「應用程式」資料夾。
2. 這個 App 沒有 Apple 開發者簽署，第一次開會被擋：到「系統設定 → 隱私權與安全性」往下找到
   「電腦維護工具」，按「仍要打開」，之後就能正常開。
   如果出現「已損毀，無法打開」，在「終端機」貼上下面這行再開一次：
   xattr -dr com.apple.quarantine "/Applications/電腦維護工具.app"

目前有的功能（0.1.0）
・垃圾檔清理：應用程式快取、瀏覽器快取、記錄檔、當機報告、Xcode 暫存、下載資料夾的安裝檔、垃圾桶。
  先掃描、確認後才清；放了 24 小時以內的檔案不清；瀏覽器開著時先不清它的快取。
・磁碟分析：最佔空間的資料夾與檔案、檔案類型；找內容完全相同的重複檔，勾選後移到垃圾桶（可放回原處）。
・電腦資訊：機型、晶片、系統版本、記憶體、磁碟健康、顯示卡與螢幕、電池健康與充電次數、網路。

權限
・平常不需要管理員權限。
・有些資料夾（例如「郵件」「訊息」、其他 App 的容器）macOS 要「完整磁碟取用權限」才讀得到；
  需要時到「系統設定 → 隱私權與安全性 → 完整磁碟取用權限」加入「電腦維護工具」。

公司統一設定
・/Library/Application Support/PcMaintenance/settings.json（與 Windows 版同樣的欄位，例如
  MinFileAgeHours、ExcludedPaths、DisabledJunkCategories、DuplicateMinSizeMB）。
・操作紀錄：~/Library/Application Support/PcMaintenance/logs
