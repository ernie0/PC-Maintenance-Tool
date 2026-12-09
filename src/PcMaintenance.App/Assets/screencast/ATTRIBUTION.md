# 傳屏大屏（screencast）出處

本資料夾的網頁程式（index.html / screen.html / mobile.html / sw.js / manifest / icons）
為第三方開源專案 **「班務大屏傳屏助手 (Screen Remote)」** 的原始檔，內嵌（vendored）進電腦維護工具，
當作「傳屏大屏」功能由本機瀏覽器開啟。

- 原始專案：https://github.com/huahua718-creator/screen-remote
- 授權：MIT License（作者：華爸的數位魔法 https://huahua-tools-portal.vercel.app）。
  上游 README 聲明採用 MIT，但上游 repo 沒有附 LICENSE 檔；授權條文全文見程式資料夾的 THIRD-PARTY-NOTICES.txt。
- 內嵌時間：2026-12-05（上游 commit 0d9057a）

## 本地變更
- `firebase-config.js` 已換成**佔位值**（移除原作者的示範 Firebase 金鑰）。
  私用需自行建立 Firebase 專案並填入，步驟見 `README.md` 的「3 分鐘設定專屬 Firebase」。
- 拿掉三個頁面頁尾的「Design by 華爸的數位魔法」署名連結（2026-12-09，使用者要求）：
  `index.html` 的 `<footer>`、`screen.html` 的 `.standby-footer`、`mobile.html` 的 `.mobile-footer` 元素。
  對應的 CSS 規則保留不動（沒有元素可套用，不影響畫面），方便與上游比對。
  作者署名與授權聲明仍保留在本檔與 THIRD-PARTY-NOTICES.txt。
- 其餘檔案維持原樣（未改）。

## 升級方式
重新從上游 repo 取檔覆蓋本資料夾，再把 `firebase-config.js` 換回佔位，並重新拿掉上面三個頁尾署名元素。
