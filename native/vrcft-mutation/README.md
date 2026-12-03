# vrcft-mutation（Rust 原生變異模組）

把 `VRCFaceTracking.Core/Params/Data/Mutation/` 每幀都要跑的數值運算移到 Rust，透過 C ABI 給 C# 呼叫。
**沒有任何外部相依套件**（只用 `std`），輸出 `vrcft_mutation.dll`（Windows）／`libvrcft_mutation.so`／`.dylib`。

## 已移植的部分

| C# 類別 | Rust 模組 | 內容 |
|---|---|---|
| `Filter` | `src/filter.rs` | One Euro 濾波：88 個表情形狀、雙眼（睜開度、瞳孔、視線 xy）、頭部 6 軸，共 102 個通道 |
| `Calibration` | `src/calibration.rs` | 64 點滾動視窗、峰值追蹤、正規化混合；`max`／`progress` 的存取以保留 LocalSettings 持久化 |
| `ParameterAdjustment` | `src/adjust.rs` | 86 個形狀＋頭部 6 軸的範圍重映射（索引表由 C# 原始碼自動產生） |
| `Correctors` | `src/correctors.rs` | 嘴巴閉合限制、嘴唇內縮限制、眼瞼混合、視線對稱化 |

**沒有移植**：`DisableOnAfk`、`UnifiedTrackingData.CopyPropertiesOf/Combined`、OSC 傳送、`TrackingMutation` 的設定／UI 反射。
這些與 UI、序列化或 .NET 物件模型綁得太緊，留在 C#。

## 行為保證（刻意與 C# 逐位元一致）

* 全程 `f32`，運算順序與 C# 相同，**不使用 FMA**（`mul_add` 會改變結果位元，已用變異測試確認測試會抓到）。
* .NET 語意：`Math.Min` 遇 NaN 回傳 NaN 且 `-0 < +0`；`Math.Clamp` 讓 NaN 通過；`Enumerable.Max(float[])` 把 NaN 排在最小（只有全 NaN 才回傳 NaN）。
* 已知的原始行為**照原樣保留**，沒有順手修正，例如：濾波器初始狀態為 0（第一幀會從 0 爬升）、`Calibration` 的 `_currentStep` 初始為 0 而非 NaN、`BlendOpposingParams` 的右眼使用已混合過的左眼值。
* 濾波器收到 NaN 時輸出 0 且不更新內部狀態（同 C#）。

## 建置

```sh
cd native/vrcft-mutation
cargo build --release          # Windows 會產生 target\release\vrcft_mutation.dll
cargo test  --release          # 黃金資料逐位元比對
cargo run   --release --example bench
```

整合進 .NET 建置：`dotnet build -p:VftBuildNative=true`（會先呼叫 cargo，再把函式庫複製到輸出目錄）。
也可以先自行建好，只要 `native/vrcft-mutation/target/release/` 底下有檔案，`VRCFaceTracking.Core.csproj` 就會複製它。

## 穩定性設計

* 載入失敗、ABI 版本不符（`vrcft_abi_version`）、表情數量與 `UnifiedExpressions.Max` 不符、或任何一次呼叫回傳非 0，
  C# 端會**永久退回原本的託管程式碼**（`NativeMutation.cs`），並記錄一行警告。環境變數 `VRCFT_DISABLE_NATIVE=1` 可強制使用託管版本。
* 所有 `extern "C"` 入口都檢查空指標與陣列長度，並用 `catch_unwind` 攔截 panic，不會讓例外穿過 FFI 邊界。
* `Filter`／`Calibration` 的狀態各自包在 `Mutex` 內，UI 執行緒按「重設校正」不會與幀更新競爭。
* 沒有 `unsafe` 的業務邏輯；`unsafe` 只出現在 `ffi.rs` 的指標轉換，每處都有 SAFETY 說明。
* 退回託管程式碼的那一刻，濾波器狀態會從頭開始（原生與託管各自持有狀態）；校正的 `max`／`progress` 每幀同步回 `CalibrationData`，所以校正結果不會遺失。

## 驗證

`tools/gen_golden.py` 是依 C# 原始碼逐行改寫的 **numpy float32 獨立參考實作**，產生 26 個情境、每個 240 幀
（隨機漫步、抖動、斜坡、NaN／±Inf／−0／非正規數、連續 NaN 進入校正視窗、退化參數如 cutoff=0 或 floor==ceil、
以及完整管線串接）的輸入與預期輸出（`tests/data/golden.txt`，約 15 MB）。`tests/golden.rs` 以兩條路徑重播：
直接呼叫 Rust 函式庫、以及經由 C ABI，所有輸出浮點數逐位元比對（NaN 視為相等），並比對校正飽和事件與 `max`／`progress`。

目前結果：`cargo test` 3/3 通過，`cargo clippy --all-targets` 無警告。
變異測試：改壞 `Math.Min` 的 NaN／−0 處理、`Enumerable.Max` 的 NaN 處理、`Math.Clamp` 邊界、改用 FMA，測試皆會失敗。

### 限制（請務必看）

* 這個環境**沒有 .NET 執行環境**，所以黃金資料來自 Python 對 C# 的改寫，而不是真的執行 C#。
  它能抓到 Rust 寫錯，但抓不到「我和 Python 參考實作對 C# 的理解一致地錯了」。
  上線前請在有 .NET 的機器上，用真正的 C#（`Filter`、`Calibration` 等）錄製相同輸入，替換 `tests/data/golden.txt` 再跑一次 `cargo test`。
* C# 端（`NativeMutation.cs` 與四個類別的修改）**尚未編譯**，只做了人工審查與 `ctypes` 呼叫 ABI 的冒煙測試。
* 沒有在 Windows 上建置過 DLL（此環境只有 Linux 工具鏈）。
* 沒有與 C# 版本做效能對照（沒有 .NET）。Rust 單獨量測：校正＋調整＋濾波＋修正器整條管線約 **1 µs／幀**（含 89 個亂數填充）。
  臉追一幀的預算約 8–16 ms，所以這一段本來就不是瓶頸；實際收益主要是**不產生託管配置**與**行為確定**，不要期待明顯的 FPS 變化。
  `UnifiedTrackingMutator.MutateData` 的 `_mutations.Where(...)`（每幀配置列舉器）、`UpdateData` 的 `Task.Run`、`CopyPropertiesOf` 這些才是 GC 壓力來源，本次沒有改動。
* 濾波迴圈寫成各通道互相獨立、可被編譯器自動向量化的形式，但沒有檢查實際產生的指令，也沒有手寫 SIMD。

## 重新產生表格與黃金資料

```sh
python3 -I tools/gen_tables.py ../../VRCFaceTracking.Core   # src/tables.rs, tests/data/tables.json
python3 -I tools/gen_golden.py                              # tests/data/golden.txt
```

`UnifiedExpressions` 或 `ParameterAdjustment` 有變動時先跑第一行；`vrcft_shape_count()` 與 C# 列舉不符時，C# 會自動停用原生路徑。

## 第二階段：每幀配置（GC 壓力）修正

依原始碼逐行檢查每幀路徑（`SendCoordinator.Emit` → `UnifiedTracking.UpdateDataSync` → `UnifiedTrackingMutator.MutateData`
→ 每個 `BaseParam.Process` → `ParameterSenderService.FlushAsync`），實際在熱路徑上的配置來源，與修正如下。
（更正：上一版說明提到的 `UnifiedTracking.UpdateData` 的 `Task.Run` 在目前程式碼中沒有任何呼叫者，真正走的是 `UpdateDataSync`。）

| 位置 | 原本每幀的配置 | 修正 |
|---|---|---|
| `BaseParam.ParamValue` | `value.Equals(_lastValue)` 把 `T?` 裝箱，**每個相關參數每幀一次** | `EqualityComparer<T>.Default`，不裝箱（NaN／相等語意不變） |
| `OscMessage.Value` setter | 值裝箱成 `object`，再 `Marshal.StructureToPtr(oscValue)` 又把 `OscValue` 結構裝箱並走一次完整封送，**每個變動的參數每幀** | 新增 `SetValue<T>`：float／int／bool 直接 `Marshal.Write*` 改寫值欄位，零配置；建構時先寫入一次完整結構（含型別標記）。其他型別沿用舊路徑 |
| `UnifiedTrackingMutator.MutateData` | LINQ `Where` 迭代器＋集合列舉器 | 索引迴圈（同樣在鎖內依序執行） |
| `UnifiedTrackingData.CopyPropertiesOf` | 逐元素迴圈 | `Array.Copy`（記憶體區塊複製） |
| `SendCoordinator.Emit` | 每次發送建立 lambda 閉包 | 委派只建立一次 |

**行為差異（唯一一處）**：舊版在第一次設值前，`OscMessage` 的原生記憶體是未初始化的（`AllocHGlobal`），
若 `sendOnLoad` 在設值前就送出會送出垃圾；現在建構時先寫入型別標記與零值。

**沒有改成 Rust 的原因**：這些配置都是 .NET 的裝箱、封送與 LINQ，物件在 C# 端產生；
改成每個參數一次 P/Invoke 反而更慢，而且無法消除裝箱。修法是讓 C# 路徑不配置，不是換語言。
沒改動的：`FlushAsync` 的 `SendQueue.ToArray()`（每次發送一個陣列）與 `Task.Run` 本身（仍有一個 `Task`），
動它們要改發送時序與 `OscSendService` 的介面，風險較高。

**驗證限制**：沒有 .NET，以上全部**未編譯、未量測**；數字僅來自程式碼閱讀，沒有 `dotnet-counters`／BenchmarkDotNet 的實測。
建議用 `dotnet-counters monitor System.Runtime` 看 `Allocation Rate` 與 `Gen 0 GC Count`，修改前後各錄 60 秒對照。

## 第三階段：直輸模式（OscPassthroughService）

* 除了 `127.0.0.1`，也監聽 `[::1]` 同一個連接埠（對方把目標寫成 `localhost` 時，Windows 常解析成 IPv6）。
* 轉送失敗原本只記 Debug 等級，現在第 1／100／1000 次失敗會記 Warning；單一異常封包不再讓整個工作階段重啟。
* 狀態列顯示「收／轉／濾掉／失敗」計數。
* 排查用的詳細記錄（收到的位址、數值、與虛擬化身參數的比對）已移除。

### 直輸模式：沒有本地模組時不送自己的預設資料

`ParameterSenderService.SuppressForwardedCategories`：直輸啟用時，若眼追（或臉追）沒有載入任何本地模組
（`UnifiedLibManager.EyeStatus／ExpressionStatus == Uninitialized`），該類別本軟體自己的輸出一律不送。
原因：沒有模組時資料只是預設值，原生的 `/tracking/eye/EyesClosedAmount`（= 1 − 睜開度）等參數仍會送給 VRChat，
而且直輸端的資料只有在 1.5 秒內有新封包才算「有輸入」，對方只在數值改變時才送的話就會時有時無。

## 直輸模式（OSC passthrough）引擎

`src/osc_filter.rs`、`src/passthrough.rs` 把「直輸模式」整條資料路徑搬到 Rust：
收封包 → 判斷臉追 / 眼追 → 依開關過濾 → 轉送，全部在 Rust 的原生執行緒內完成，
C# 的 `OscPassthroughService` 只負責啟動 / 停止、推送臉追眼追開關、每 100 ms 讀一次統計。

| 項目 | 內容 |
|---|---|
| 接收 | `127.0.0.1:<直輸接收連接埠>`，另外盡力監聽 `[::1]`（綁不上不算錯誤） |
| 轉送 | 單一送出 socket，依目標 IP 版本選 IPv4 / IPv6 |
| 過濾 | 與 `OscPassthroughFilter.cs` 一致：被保留的訊息逐位元組原樣轉送；bundle 只有「部分保留」時才重組 |
| 每個封包的配置 | 0（接收緩衝區與重組緩衝區在執行緒啟動時各配置一次） |
| 開關 | 原子變數，切換後下一個封包立刻生效 |
| 統計 | 收 / 轉 / 濾掉 / 失敗計數、最近一次收到眼追 / 臉追資料距今多久、IPv6 是否監聽、接收執行緒是否異常 |

C ABI（`vrcft_pt_*`）：`start`、`stop`、`set_forward`、`stats`、`last_error`、`abi_version`、`stats_size`。
同樣的 C# 端慣例：載入失敗、ABI 或結構大小不符、啟動回報內部錯誤時，自動改用原本的託管實作；
接收連接埠被占用則照舊顯示錯誤狀態。`VRCFT_DISABLE_NATIVE=1` 可強制使用託管版。

### 眼追「暫態封包」保護
有些軟體剛連線時只會送一小串眼追封包（通常是閉眼預設值）就不送了。轉發這一串會讓 VRChat 一直停在閉眼。
所以眼追資料必須**持續輸入 1.5 秒**才算數：之前的眼追封包不轉發、也不算「有輸入」（本軟體自己的眼追不會被壓掉）；
中斷超過 1 秒就重新計時。臉追不受影響。常數：Rust `EYE_HOLD_MS`／`EYE_RUN_GAP_MS`，C# 託管版 `EyeHoldMs`／`EyeRunGapMs`。

### 穩定性
* 暫時性錯誤（讀取逾時、被中斷、Windows 的 ICMP `ConnectionReset`、`WSAEMSGSIZE`）直接略過，不影響後續封包。
* 連續 50 次未知接收錯誤才判定執行緒失效，C# 端看到 `Failed` 會記錄並重建工作階段。
* 接收迴圈包在 `catch_unwind` 內，panic 不會跨出 FFI，只會標記失敗讓 C# 重啟。
* 停止時最多等 100 ms 讓接收執行緒結束（讀取逾時就是檢查停止旗標的間隔），然後才釋放 socket，
  所以重啟後馬上可以重新綁定同一個連接埠。
* C# 端對原生工作階段的每個呼叫都與 `Dispose` 以鎖互斥，輪詢晚到也不會碰到已釋放的指標。

### 驗證
* `tools/gen_osc_golden.py` 先把 C# 過濾器逐行改寫成 Python 參考實作，再把 Rust 使用的「單一輸出緩衝區 + truncate / 回填長度」
  演算法也寫成 Python，兩者在 16000 個隨機案例上必須完全一致（含巢狀 bundle、深度上限、損毀 bundle、尾端多餘位元組、
  大小寫、`eyebrow` 邊界），才會寫出 `tests/data/osc_filter_golden.txt`。
* `tests/passthrough.rs`：重播上述資料；並以真實的 loopback UDP socket 測轉送、開關切換、部分過濾的 bundle、
  重複綁定同一連接埠、停止速度、目標沒人收時不當機，以及 C ABI 的往返與空指標。
* `src/osc_filter.rs` 內另有手寫的單元測試。

### 限制（請務必看）
* 撰寫這些程式的環境**沒有 Rust 工具鏈、沒有 .NET，也沒有 `rust-anything` CLI**，所以 Rust 與 C# 都**還沒有被編譯或執行過**；
  只有 Python 端的演算法對照有實際跑過。請先執行 `cargo test --release`，再 `dotnet build -p:VftBuildNative=true`。
* Python 參考實作是我依 C# 原始碼改寫的，不是真的執行 C#；若要更有把握，請用真正的 C# `OscPassthroughFilter` 錄一份相同輸入的輸出取代黃金資料。
* 效能提升**尚未實測**。預期的好處是：不再有每封包的 `async` 狀態機、GC 壓力與 `List`/`byte[]` 配置，
  且接收執行緒不再受 .NET 執行緒集區影響；實際差多少請在你的機器上量。
* 只用 `std`，因此沒有調大 socket 接收緩衝區（`SO_RCVBUF`）；若高負載下仍掉封包，可再加 `socket2` 相依來設定。
