// firebase-config.js
// 傳屏大屏需要一個「信令通道」才能讓大屏與手機跨網際網路配對，這裡用 Firebase Realtime Database。
// 請替換為「你自己的」Firebase 專案金鑰（3 分鐘免費建立，步驟見同資料夾 README.md）。
// 注意：不要沿用別人的示範金鑰，否則會與他人共用同一個配對空間、資料對方看得到。
//
// 建好後把下面四個值換成你的：
export const firebaseConfig = {
  apiKey: "YOUR_API_KEY",
  authDomain: "YOUR_PROJECT_ID.firebaseapp.com",
  databaseURL: "https://YOUR_PROJECT_ID-default-rtdb.asia-southeast1.firebasedatabase.app",
  projectId: "YOUR_PROJECT_ID"
};
