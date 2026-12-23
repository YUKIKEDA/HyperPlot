# HyperPlot 設計 v1

現行の設計だけを記す。何を満たすかは [requirements.ja.md](./requirements.ja.md)（要件の正本）、捨てた案は [design-decisions.md](./design-decisions.md)、実測を理由にした判断は [adr/](./adr/)、順序と状態は [roadmap.md](./roadmap.md) にある。要件の ID（D-1、R-2 など）は要件定義書のものを指す。

## 0. 目標・制約・外部依存の基準

C# / .NET 10 のプロットライブラリで、NativeAOT・10 億点の対話的な描画・Grammar of Graphics の構成・高度なインタラクションを両立させる（要件 §1）。

設計を貫く制約は次の 3 つである。

1. **フレームの仕事は画面の大きさで決まる**: 1 フレームの CPU 時間・GPU への転送・描画の量は、データの点数ではなく画素数と系列数で抑える。データの点数に比例する仕事（O(N)）は、フレームの外のワーカーで一度だけ行い、結果の索引をフレームで使う（不変条件 2）
2. **正しさを間引きで失わない**: 間引きは見た目を変えない方法（M4、§5.5.1）を既定とし、近似を使うときは誤差の上限を設計に書く
3. **ライブラリ本体は NativeAOT のまま**: リフレクション・実行時のコード生成を使わない。型に応じた表が要るときは手で書くか Source Generator で生成する

**外部依存の基準**: 依存を避けること自体は目的ではない。避けたいのは (1) 性能の最適化を手元に置けなくなること、(2) Windows で追加のネイティブ DLL を配布すること、(3) NativeAOT の障壁、の 3 つである。次をすべて満たすものは使ってよく、実測で理由が出たら自作に置き換える。

1. trim / AOT の警告ゼロで NativeAOT にリンクできる
2. Windows で追加の DLL を配布しない（OS の部品は使ってよい）
3. フレームの経路に入るなら、時間とアロケーションを自分たちで測れ、型が公開 API に出ない
4. MIT と両立するライセンスで、保守されている

### Dependency Decision Matrix

| 領域 | 自作 | 依存 | 理由 |
| --- | :---: | --- | --- |
| D3D11 / DXGI / D3D9Ex / DirectWrite の宣言 | | ○ TerraFX.Interop.Windows | 抽象層のない生成済みの宣言だけ。COM の vtable を直接呼ぶ。XylemUI と同じ |
| GPU の抽象（§5.2） | ○ | | 決まった数のパイプラインだけを持つ薄い層。汎用の GPU 抽象（Silk.NET・Vortice）は使わない |
| シェーダのコンパイル | ○（生成器） | Windows SDK の `fxc.exe`（ビルド時のみ） | 実行時の `d3dcompiler_47.dll` を持たない。生成物のバイトコードはリポジトリに入れる（§5.7） |
| テキストの整形とラスタライズ（Windows） | | ○ DirectWrite（OS） | 日本語のフォールバックと整形を OS に任せる。グリフのアトラスは自作（§5.6） |
| テキスト（macOS / Linux） | | 後の行で決める | XylemUI.Text（HarfBuzz）を使う案が第一候補 |
| PNG の書き出し | ○ | `System.IO.Compression`（BCL） | 書き出しだけなら小さい。zlib は BCL のもの |
| SIMD・数値 | | BCL（`System.Runtime.Intrinsics`、`System.Numerics`） | |
| メモリマップ | | BCL（`MemoryMappedFile`） | |
| WPF のホスト | | WPF（.NET の一部） | `HyperPlot.Wpf` だけが参照する |
| テスト・計測 | | xUnit v3、BenchmarkDotNet、`Microsoft.Extensions.TimeProvider.Testing`、`Microsoft.Testing.Extensions.HangDump`（止まったテストのダンプ、Issue #260） | テストとベンチマークのプロジェクトだけが参照する |
| Linux の GPU | | 後の行: wgpu-native | ドライバの組み合わせへの対応を小さなチームで続けられないため（XylemUI と同じ判断） |
| macOS の GPU | ○（後の行） | | Metal を Obj-C ランタイム経由で直接呼ぶ |

### 0.1 NativeAOT とランタイム

- 対象は .NET 10、C# 14。リリースは NativeAOT、開発は JIT（デバッガ・Hot Reload）で、両者の挙動は同じにする
- `src/` のプロジェクトは `IsAotCompatible`。ただし `HyperPlot.Wpf` だけは例外である。WPF 自体が NativeAOT と trim に対応しないので `IsAotCompatible=false` にする。それでも自身のコードではリフレクションを使わない
- 文化に依存する API を使わない（`InvariantGlobalization` で動く）。数値の書式は不変のカルチャを既定にし、利用者が書式の関数を渡せる
- 時刻は `TimeProvider` からだけ取る（§8.3）
- `unsafe` のコードを置いてよいのは、GPU のバックエンド、ホストのアダプタ、Core のデータ層のストレージ（ネイティブメモリとメモリマップのチャンク、§3.2）だけである（`.cursor/rules/interop.mdc`）

## 1. アーキテクチャ

```mermaid
graph TD
    subgraph App[利用者のコード]
        API[Plot / Layer の C# API]
        Cols[列: 配列・ネイティブメモリ・メモリマップ]
    end
    subgraph Core[HyperPlot.Core]
        Data[データ層 §3<br/>列・チャンク・LOD・タイル索引]
        Gog[GoG 層 §4<br/>仕様・スケール・Stat・コンパイル]
        Scene[シーン §4.6・§5.4<br/>パネル・ガイドの配置・層]
        Inter[インタラクション §6<br/>ビュー・ツール・ヒットテスト・選択]
        IR[描画 IR §5.1<br/>RenderList・常駐キャッシュ]
        Work[ワーカー §8.1]
    end
    subgraph Backend[描画バックエンド]
        D3D[HyperPlot.Rendering.D3D11<br/>D3D11・DirectWrite]
        Later[後の行: Metal / wgpu]
    end
    subgraph Host[ホスト §7]
        Wpf[HyperPlot.Wpf]
        Xy[後の行: HyperPlot.XylemUI]
        Ava[後の行: HyperPlot.Avalonia]
        Headless[ヘッドレス]
    end
    API --> Gog
    Cols --> Data
    Data --> Gog
    Gog --> Scene
    Scene --> IR
    Inter --> Scene
    Data -.O(N) の仕事.-> Work
    IR --> D3D
    IR --> Later
    Wpf --> D3D
    Headless --> D3D
    Wpf -- 入力・大きさ・DPI・フレームの時機 --> Inter
```

1 枚の図（複数のプロット・ファセットを含む）は 1 つの `PlotEngine` が受け持つ。ホストは `PlotEngine` に描画先・入力・大きさ・DPI を渡し、`PlotEngine` が「次のフレームが要る」と言ったときにだけフレームを描かせる（§8.2）。何も変わらなければフレームを描かない。

## 2. プロジェクト構成

### 2.1 プロジェクト一覧

プロジェクトはそれを必要とする Issue の PR で作る（`docs/conventions.md`）。以下は予定の全体である。

| プロジェクト | TFM | 責務 |
| --- | --- | --- |
| `src/HyperPlot.Core` | `net10.0` | データ層・GoG 層・シーン・インタラクション・描画 IR・テキストの契約・ワーカー。GPU にも UI にも依存しない |
| `src/HyperPlot.Rendering.D3D11` | `net10.0-windows10.0.17763.0` | D3D11 のバックエンド（§5.3）とそのオフスクリーンの描画先、DirectWrite のテキスト（§5.6） |
| `src/HyperPlot.Wpf` | `net10.0-windows10.0.17763.0`（WPF） | `HyperPlotView`。D3DImage との共有（§7.2）。AOT の対象外 |
| `src/HyperPlot.Testing` | `net10.0` | 画像の比較（`GoldenImage`、§10.1、行 S3）。偽の時刻と入力の列の再生は、それを使う行で足す。テストと利用者のテストが使う |
| `src/HyperPlot.XylemUI` | 後の行 | XylemUI のホスト |
| `src/HyperPlot.Avalonia` | 後の行 | Avalonia のホスト |
| `src/HyperPlot.Rendering.Wgpu` / `.Metal` | 後の行 | Linux / macOS のバックエンド |
| `tests/*.Tests` | | 各 src プロジェクトのテスト |
| `samples/` | | `WpfPlot`（`HyperPlotView` の時系列・ファセット・図のタブと、プロットの上に重ねた WPF のボタン。JIT で動かす、行 W1a、§7.2）、`HelloPlot`（メモリの 1e6 点の線をヘッドレスで PNG に書く。NativeAOT の検査と要件 P-10 に使う、行 S1）、`BillionSeries`（1e9 点のメモリマップのファイルを複数の系列で、全体と拡大の PNG に書く、行 S1）、`WpfGallery` など |
| `benchmarks/HyperPlot.Benchmarks` | | BenchmarkDotNet によるカーネルの計測 |
| `benchmarks/HyperPlot.DataPath` | | GPU を使わないデータの経路の計測（NativeAOT）と、計測のデータの生成器（§9） |
| `benchmarks/HyperPlot.E2E` | | ヘッドレス描画のフレーム時間、GPU 時間、メモリ（NativeAOT）。行 S2 で作る |
| `tools/ShaderGen` | | HLSL を `fxc` でコンパイルし、バイトコードを C# のファイルに書き出す（§5.7） |

データ層を別のアセンブリ（`HyperPlot.Data`）に分けることは、利用者からの要求が出るまでしない。利用者が使う型の名前空間は `HyperPlot` 1 つにし（`using HyperPlot;` だけで書ける）、層はフォルダで分ける。バックエンドが実装する契約だけは `HyperPlot.Rendering` に置く（§5.2）。

### 2.2 依存方向

```text
HyperPlot.Core  ←  HyperPlot.Rendering.D3D11  ←  HyperPlot.Wpf
       ↑                                    ↖
HyperPlot.Testing                          （ヘッドレスは Rendering.D3D11 だけで動く）
```

- `HyperPlot.Core` は描画のバックエンドもホストも参照しない（不変条件 1）
- バックエンドは Core の描画 IR（§5.1）と GPU の抽象（§5.2）を実装する
- ホストはバックエンドとコアをつなぐ。UI フレームワークの型はホストのプロジェクトの外に出ない

## 3. データ層

### 3.1 列

列は 1 つの型の値の並びで、長さは `long` である。

```csharp
public abstract class Column                           // Column<T> と UniformColumn の基底
{
    public long Length { get; }
    public int ChunkCount { get; }
    public long Version { get; }                       // 追記・変更で増える
    public static UniformColumn Uniform(double start, double step, long length);
    public static UniformColumn UniformInteger(long start, long step, long length);   // 行 D2
}

public sealed class UniformColumn : Column              // 値を持たない等間隔の列（下の「暗黙の列」）
{
    public double Start { get; }
    public double Step { get; }
    public double Last { get; }
    public bool IsInteger { get; }                     // UniformInteger で作った列（行 D2）
    public bool TryGetInteger(out long start, out long step);   // 整数の列の正確な開始値と刻み（行 D2）
    public double GetValue(long index);
}

public sealed class Column<T> : Column, IDisposable where T : unmanaged, INumber<T>
{
    public ReadOnlySpan<T> GetChunk(int chunkIndex);   // 1 チャンク分の連続領域
    public ChunkStats<T> GetStats(int chunkIndex);     // §3.2
    public void Invalidate(long start, long length);   // 包んだ領域を利用者が書き換えたとき
}
```

- `INumber<T>` の制約は、統計のカーネル（§3.2）と統計の結合が `T` の比較と NaN の判定を要るためである。値の型の一覧に入らない数値の型は、作るときに `NotSupportedException` になる

- 値の型: `float`・`double`・`int`・`long`・`byte`。カテゴリは `CategoricalColumn`（行ごとの番号と名前の並び、行 G7b、§4.2）。日時は `long` の列に time のスケールで意味を与える。単位と起点はスケールが持ち、既定は .NET のティック（100 ns、0001 年起点）で、ns・µs の Unix 起点の列もそのまま描ける（Issue #11。単位と起点の API は行 G2）。値が 2^53 を超えても、スケールの空間の原点と差（§3.6）で精度を保つ。
- 要素ごとの仮想呼び出しを避けるため、読み出しの単位はチャンク（`ReadOnlySpan<T>`）である。ストレージの違い（§3.2）はチャンクを取り出すところで一度だけ分岐する
- **暗黙の列**: 等間隔の X（`UniformColumn`: 開始値と刻み、要件 D-5）は値を持たない。時系列で最も多い形で、索引も二分探索も要らない。作り方は 2 つある（行 D2、Issue #11）
  - `Column.Uniform(double start, double step, long length)`: i 番目の値は `start + i * step` を倍精度で計算する（FMA の 1 回の丸め）
  - `Column.UniformInteger(long start, long step, long length)`: 整数の等間隔の列（日時のティック、ns の時刻）。i 番目の値は `start + i * step` で、`long` で正確である。`step` は正、`length` は 0 以上で、最後の値 `start + (length − 1) * step` が `long` に入らなければ `ArgumentOutOfRangeException`。`UniformColumn.IsInteger` が真になる。`double` の `start` では 2^53 を超える開始値が丸まる（2026 年のティックで 128 ティック単位）ので、別の口にする。同じ名前 `Uniform` の多重定義にしないのは、`Column.Uniform(0, 1, n)` のような整数の引数が `long` 版に解決され、今の呼び出しの意味が変わるからである（スクラッチでコンパイルして確かめた）
  - `Start`・`Step`・`Last`・`GetValue(long index)` は、どちらの列でも `double` を返す（整数の列で 2^53 を超える値は丸まる）。M4 と学習は、整数の列の値を `long` のまま読み、原点との差（§3.6）にする
  - `TryGetInteger(out long start, out long step)`: 整数の列なら正確な開始値と刻みを返して真、`double` の列なら 0 と 0 を返して偽。公開の M4 を直接つなぐ呼び出し側（§4.9、`BillionSeries`）が `ScaleOrigin` と境界を正確に作るための口で、i 番目の値は `start + i * step`（`long` で正確）である。`double` の列で投げる口（`IsInteger` が偽なら `InvalidOperationException`）にしないのは、型の種類の取り違えで公開のメソッドが投げないためである（`.cursor/rules/csharp.mdc`、PR #86 のレビュー）
- **欠損**: `float` / `double` は NaN を欠損とする。整数の列は任意の有効ビット列（1 ビット/要素）を持つ
- **表**（行 G1）: `DataTable` は長さの等しい名前付きの列の集合である。API は型付きの参照 `ColumnRef<T>`（表と列の位置）で列を指す。文字列の列名は `table.Col<float>("y")` で参照に解決し、その時点で型を確かめる

```csharp
public sealed class DataTable
{
    public static DataTableBuilder Create();
    public long Length { get; }                         // すべての列の長さ。列がなければ 0
    public int ColumnCount { get; }
    public string GetName(int index);
    public Column GetColumn(int index);
    public ColumnRef<T> Col<T>(string name) where T : unmanaged, INumber<T>;
    public CategoryRef Cat(string name);                // 行 G7b。名前の列が CategoricalColumn でなければ ArgumentException
}

// 行 G7b: カテゴリの列（Issue #159）。行ごとのカテゴリの番号と、カテゴリの名前の並び。メモリの上で不変
public sealed class CategoricalColumn : Column
{
    public int CategoryCount { get; }
    public IReadOnlyList<string> Categories { get; }    // 番号の順の名前
    public int GetCode(long index);                     // 0 ≤ 番号 < CategoryCount、欠けは −1
}
// Column の作り方に足す:
//   public static CategoricalColumn Categorical(ReadOnlySpan<string?> values);                                  // カテゴリは名前の昇順（序数）
//   public static CategoricalColumn Categorical(ReadOnlySpan<string?> values, ReadOnlySpan<string> categories);  // 与えた順

public readonly struct CategoryRef : IEquatable<CategoryRef>      // 行 G7b。カテゴリの列への型つきの参照
{
    public DataTable Table { get; }
    public int Index { get; }
    public CategoricalColumn Column { get; }
    public ColumnRef ToColumnRef();
    // Equals・GetHashCode・== と != を持つ
}

public sealed class DataTableBuilder
{
    public DataTableBuilder Add(string name, Column column);
    public DataTable Build();
}

public readonly struct ColumnRef : IEquatable<ColumnRef>          // 型を忘れた参照（仕様の型が持つ）
{
    public DataTable Table { get; }
    public int Index { get; }
    public Column Column { get; }                                 // Table.GetColumn(Index)
    // Equals・GetHashCode・== と != を持つ
}

public readonly struct ColumnRef<T> : IEquatable<ColumnRef<T>> where T : unmanaged, INumber<T>
{
    public DataTable Table { get; }
    public int Index { get; }
    public Column Column { get; }
    public static implicit operator ColumnRef(ColumnRef<T> reference);
    public ColumnRef ToColumnRef();                               // 暗黙の変換の名前つきの代わり（CA2225）
    // Equals・GetHashCode・== と != を持つ
}
```

  - `Col<T>` は、列が `Column<T>` なら、または列が `UniformColumn` で、`IsInteger` が偽で `T` が `double` か、`IsInteger` が真で `T` が `long` なら参照を返す（§3.1 の暗黙の列）。名前がなければ、型が合わなければ、どちらも名前と実際の型を書いた `ArgumentException`。名前は大文字と小文字を区別する（序数の比較）
  - `Add` は、名前が null なら `ArgumentNullException`、空か、すでにある名前なら `ArgumentException`。`column` が null なら `ArgumentNullException`。`Build` は、列の長さがそろっていなければ、名前と長さを書いた `ArgumentException`。`Build` の後のビルダは使えない（`InvalidOperationException`）
  - 表は列を持つだけで、列の持ち主ではない。`DataTable` は `IDisposable` ではなく、列の寿命は利用者が持つ
  - `ColumnRef` と `ColumnRef<T>` の等しさは、表の同一性（参照）と位置の組である。`default` の参照は表を持たず、仕様に渡すと `ArgumentException`。`default` の参照の `Table` と `Column` は `InvalidOperationException` を投げる
- **ゼロコピー**: 利用者の `T[]`・`Memory<T>`・ポインタ（`Column.Wrap<T>(T* pointer, long length)`）を写さずに包める（要件 D-3）。ポインタは `Memory<T>` の `int` の上限を超える長さを包め、メモリの寿命は利用者が持つ。包んだ領域を利用者が書き換えたら `column.Invalidate(start, length)` を呼ぶ契約とする。写す API は名前に `Copy` を含める

### 3.2 チャンクとストレージ

- **チャンク**: 2^20 要素（1,048,576）。2 の冪なので、要素の位置からチャンクと内側の位置をシフトとマスクで求められる。`float` で 4 MiB、`double` で 8 MiB になり、ワーカーの仕事の単位にもなる
- **ストレージ**は 3 種類である（要件 D-2）。

| 種類 | 実体 | 用途 |
| --- | --- | --- |
| マネージド | `T[]` または `Memory<T>` | 小〜中規模、利用者の配列を包む |
| ネイティブ | `NativeMemory.AlignedAlloc`（64 バイト境界）をチャンクごとに列が持つ。または利用者が持つメモリをポインタと `long` の長さで包む（写さない。境界は利用者のメモリのまま） | 追記・リングバッファ・大規模なメモリ上のデータ、計測機器のバッファ |
| メモリマップ | `MemoryMappedFile` のビュー。列の範囲を 1 つのビューで写像し、チャンクはその中の位置で切り出す | RAM に載らない 10 億点のファイル |

- メモリマップの列は、生のリトルエンディアンの配列のファイル（先頭のオフセット・型・長さを指定）を読む。ファイル形式の網羅はしない（要件 D-8）
- **チャンクの統計**: チャンクごとに SIMD で `min`・`max`・最初と最後の値・和（`double`、NaN を除く）・値の数・NaN の数・単調非減少かどうかを計算し、`ChunkStats<T>` に持つ。統計は初めて読まれたときに計算して持ち、`Invalidate` でそのチャンクの分を捨てる（チャンクごとの世代で、古い世代の結果を返さない）。ワーカー（§8.1）は、ピラミッド（§3.3）を作るときに、統計がまだないチャンクの統計を水準 1 と同じ走査で計算して持つ。ピラミッドを作らない列（M4 の X など）は、`PlotWorkerPool.PrecomputeStats` で先に計算させる。追記（§3.5）では、チャンクを足したときに計算させる。スケールの domain（§4.2）、Y の自動範囲（§6.2）、X の二分探索の絞り込みは、まずこの統計を読む。統計の総数はチャンクの数（10 億点で 954 個）なので、全体の範囲が O(チャンク数) で分かる

### 3.3 LOD ピラミッド（時系列）

X が単調増加の列（時系列、要件 D-4）では、Y の列ごとに min / max のピラミッドを作る。

- **水準**: 水準 ℓ（ℓ = 1, 2, …）のバケットは 64 · 8^(ℓ−1) 要素（64、512、4096、32768、262144）で、各バケットに Y の min と max を持つ。1 チャンク（2^20 要素）の中に 5 水準が収まり、それより上はチャンクの統計（§3.2）がピラミッドの頂点を兼ねる
- **大きさ**: 2/64 + 2/512 + … ≈ 3.6%（要素と同じ型で min と max を持つ場合）に、バケットごとの NaN でない値の数（`float` で約 0.5%、下の「メモリ」）を足して約 4.1%。行 I4b のバケットの和（下）を足して約 4.15%。要件 P-8（10% 以下）に収まる
- **バケットの和**（行 I4b、Issue #390 の決定 4）: 水準 3（4,096 要素）のバケットに、NaN を除いた値の和（`double`）を足す。範囲の平均（§6.5 の「計測」）を、範囲の内側はチャンクの統計の和とこの和で、端は高々 2 × 4,096 個の元の値で求めるためである。1e9 点で約 2 MB（1e9 / 4,096 × 8 バイト、`float` の列の約 0.05%）。水準 1 を作るために元の値を読む同じパスで、4,096 要素ごとに足す（元の値を読み直さない）
- **作り方**: チャンクごとに独立なので並列に作れる。水準 1 は生データを 1 回読む SIMD の min / max、それより上は下の水準から作る。メモリの帯域で律速する
- **欠損**: NaN は min / max から除き、バケットごとに NaN でない値の数を持つ（折れ線を切る場所を見つけるため、要件 D-7。下の「NaN でない値の数」）
- **単調変換との関係**: スケールの変換（log、sqrt など、§4.2）が単調増加なら、変換後の min / max は min / max の変換と等しい。単調減少なら入れ替わる。したがってピラミッドは生の値で 1 つ作れば、どの単調なスケールにも使える
- **X が等間隔でない場合**: 画素の境界に当たる要素の位置を X の二分探索で求める。チャンクの統計で探す範囲をチャンク 1 つに絞ってから探す。前の境界より後だけを探すとき（行 C4a から）は、両端の値から等間隔だと見なした位置を先に読み、そこから両側へ幅を倍にしながら範囲を絞り、その中を二分探索する。時刻の列はほぼ等間隔なので、離れた 25 か所ほどを読む代わりに、近くの数か所を読めば済む。等間隔から遠い列でも、読む回数は二分探索のおよそ 2 倍までである（`docs/benchmarks/c4a-append.md`）

**区間の min / max の問い合わせ**: 要素の区間 [a, b) の min / max は、区間に完全に含まれる最も粗い水準のバケットを組み合わせて求め、両端だけ細かい水準に降りる。生データを大きさ 1 の水準 0 と数え、両端は水準 0 まで降りる。結果に誤差はない。

- 両端で読む生データは、それぞれ最大 63 要素（次の 64 要素の境界まで）である。その先は、区間に完全に含まれる最も粗い水準のバケットにつなぐ
- M4（§5.5.1）も同じ問い合わせを使う。両端で読む生データは、first / last のために読む境界の要素から 63 要素以内（`float` で 252 バイト）なので、メモリマップのデータでも新しく触るページはほとんどない
- min / max の要素の位置は、その値を持つバケットを水準 0 まで降りて求める。同じ値が複数あるときは、区間の中で最初に現れる位置をとる
- 両端を粗い水準で止め、バケットを中心で含める誤差つきの問い合わせは採らない（`design-decisions.md` の「M4 の入出力」）

**型と持ち主**（ロードマップ C2）。ピラミッドは列とは別のオブジェクトで、ワーカー（§8.1）が作る。列（§3.1）はワーカーを知らない。同じ列に複数のピラミッドを持ってもよい。

```csharp
public sealed class PlotWorkerPool : IDisposable
{
    public PlotWorkerPool(int threadCount);
    public static PlotWorkerPool Shared { get; }       // ProcessorCount − 1 本（最小 1 本）
    public int ThreadCount { get; }
    public MinMaxPyramid<T> BuildPyramid<T>(Column<T> column) where T : unmanaged, INumber<T>;
    public Task PrecomputeStats<T>(Column<T> column) where T : unmanaged, INumber<T>;  // X の列のチャンクの統計（§5.5.1）
    public void Dispose();
}

public sealed class MinMaxPyramid<T> : IDisposable where T : unmanaged, INumber<T>
{
    public Column<T> Column { get; }
    public long Version { get; }                       // チャンクが 1 つできるたびに増える
    public bool IsComplete { get; }                    // すべてのチャンクが列の今の世代でできている
    public Task Completion { get; }                    // 最初の構築がすべて終わったとき
    public Exception? Fault { get; }                   // チャンクを読む中で起きた例外
    internal Task WhenComplete();                      // 行 G1: 世代の古いチャンクを要求し、IsComplete が真になったら終わる（§4.8 のヘッドレスの待ち方）
    public MinMax<T> GetMinMax(long start, long length);
    public void Dispose();
}

public readonly struct MinMax<T> where T : unmanaged, INumber<T>
{
    public T Min { get; }
    public T Max { get; }
    public long Count { get; }                         // NaN でない値の数。0 なら Min と Max は default
    public bool HasNaN { get; }                        // 区間に NaN がある（すべてが NaN でも真）
    public bool IsProvisional { get; }                 // できていないチャンクを計算済みの統計で代えた（統計もなければ何も足さない）
}
```

- `BuildPyramid` はすぐに返り、チャンクごとの仕事をワーカーに積む。長さ 0 の列のピラミッドは、作った時点でできている
- **破棄の順**: ピラミッドは列より先に破棄する。構築中のピラミッドは列のチャンクを読むので、列を先に破棄すると、ネイティブとメモリマップのストレージでは列の契約（§3.1、`Dispose` と読み出しを並行させない）を破る
- **メモリ**: チャンクごとに、5 水準を `NativeMemory.AlignedAlloc`（64 バイト境界）の 1 ブロックに置く。列のストレージ（メモリマップを含む）によらない。長さ n のチャンクのバケットの数は Σ_{ℓ=1..5} ⌈n / (64 · 8^(ℓ−1))⌉ で、各バケットは min と max（2 · sizeof(T) バイト）と NaN でない値の数を持つ。min と max は、1e9 点の `float` で 1e9 × 8 B × (1/64 + 1/512 + 1/4096 + 1/32768 + 1/262144) ≈ 143 MB、`double` で約 286 MB になる。数は、バケットの大きさが入る最小の幅で持つ（水準 1 の 64 は 1 バイト、水準 2〜4 の 512・4096・32768 は 2 バイト、水準 5 の 262144 は 4 バイト）。1e9 点で 15,625,000 × 1 B + 1,953,125 × 2 B + 244,141 × 2 B + 30,518 × 2 B + 3,815 × 4 B ≈ 20.1 MB（`float` の元データの 0.50%）である。これに端数のバケット（チャンクあたり最大 5 個）が加わる
- **NaN でない値の数**: バケットごとに NaN でない値の数を持つ。数がバケットの大きさと同じなら「NaN なし」、0 なら「すべて NaN」、その間なら「一部が NaN」で、すべて NaN のバケットの min / max は使わない。`GetMinMax` の `Count` は、区間を覆うバケットの数を足すだけで求まり、区間の長さによらない（生データを数えるのは両端の最大 63 要素ずつ）。M4 は、この数で NaN の切れ目を見つけ、すべて NaN のバケットを飛ばして NaN でない要素を探す（§5.5.1）
- **構築**: 1 チャンクが 1 つの仕事である。ワーカーは、統計（§3.2）がまだないチャンクでは、統計と水準 1 を生データの 1 回の SIMD の走査で作り、統計を列に持たせる。統計がすでにあるチャンク（`PrecomputeStats` や `GetStats` の後）では、水準 1 だけを走査する。水準 2〜5 は下の水準から作る。1 回の走査は、統計と水準 1 を別々に走査するときの 0.53〜0.72 倍の時間で、水準 1 だけの走査は 1 回の走査より速い（行 B1 の計測、参照機、L3 に収まらない 64 チャンク、`docs/benchmarks/b1-data-layer.md`）。1 回の走査の結果は、統計のカーネルと水準 1 のカーネルを別々に回した結果と同じ値である。`Sum` は足す順が同じなのでビットまで同じで、min / max は 0 の符号だけが違いうる（x64 の `minps` は両方が 0 のとき 2 つ目の引数を返すので、−0 と +0 を積む順で符号が変わる）
- **順番**: 要求のあったチャンクを先に、残りを位置の順に作る。問い合わせや M4 が、まだできていないチャンクに当たると、そのチャンクを要求する。要求はチャンクごとのフラグを立ててワーカーを起こすだけで、確保も待ちもしない（不変条件 3・7）
- **暫定**: まだできていないチャンク（世代が古いものを含む）は、問い合わせの中で、すでに計算されたチャンクの統計（§3.2）で代え、結果に `IsProvisional` を立てる（不変条件 4）。暫定の経路は統計を計算しない。計算すると、ワーカーがまだ触っていないチャンクを呼び出し側のスレッドで走査し、構築の直後の全体表示でフレームの経路が O(N) になる（不変条件 2、要件 P-2）。統計もまだないチャンクは、結果に何も足さずに暫定にする。区間のチャンクがすべて統計もないとき、`GetMinMax` は `Count` 0、`Min` と `Max` は `default`、`HasNaN` は偽で、`IsProvisional` が真になる。「すべて NaN」の結果（`HasNaN` が真）とも `Count` 0 が同じなので、まだ答えのないことは `IsProvisional` で見分ける。区間がチャンクを丸ごと含み、統計があるなら、統計がそのまま正しいので暫定にしない。チャンクの一部だけを含むなら、min / max・`Count`・`HasNaN` はチャンク全体の値になり、範囲が広がる。利用者が値を書き換えてまだ `Invalidate` を呼んでいないときなど、ブロックが生データと食い違う（ブロックの min / max の値が生データに見つからない）チャンクも、暫定で答える。描く側は `Version` の変化で描き直す。見えているチャンクを先に作るので、暫定の表示は見えている範囲から先に正しい表示に替わる（替わるまでの時間は行 B1 で測る。§9）
- **チャンクの状態**: ピラミッドはチャンクごとに次の状態を 1 つ持ち、状態の書き換えは比較交換（CAS）で行う。ブロックは `BuildPyramid` で全チャンク分を確保する（1e9 点で 954 回の `AlignedAlloc`）ので、読む側がブロックのないチャンクに当たることはない

| 状態 | 意味 |
| --- | --- |
| 未構築 | まだ作っていない。積まれているが、要求はない |
| 要求あり | 問い合わせか M4 が要求した。先に作る |
| 処理中 | 1 つのワーカーが書いている |
| できた | ブロックが、記録した列の世代で正しい |
| 失敗 | 作る中で例外が起きた |

  - 規則 1: 1 つのチャンクに書くワーカーは同時に 1 つである。ワーカーは状態を「未構築」か「要求あり」から「処理中」へ CAS で替えられたときだけ書く。seqlock は書き手が 1 つであることを前提にする
  - 規則 2: 書き終えたワーカーは、列のチャンクの世代を読み直す。書き始めのときと同じなら「できた」にする。違えば（処理中に `Invalidate` が来た）「未構築」に戻して自分で積み直す
  - 規則 3: 「失敗」のチャンクは、要求されても積まない。そのチャンクの世代が進んだとき（`Invalidate`）に限り、次に読まれたときに「要求あり」に戻る。新しい `BuildPyramid` は新しいピラミッドを作るので、失敗を持ち越さない
  - 許す遷移: 未構築 → 要求あり（要求）、未構築・要求あり → 処理中（ワーカー）、処理中 → できた・未構築（規則 2）・失敗、できた → 要求あり（読んだときに世代が古い）、失敗 → 要求あり（世代が進んだ後に読まれた）。これ以外（たとえば 2 つ目のワーカーが処理中のチャンクを取る、世代の変わらない失敗を要求で積む）は起きない
- **世代と公開**: 各チャンクのブロックは、作ったときの列のチャンクの世代（§3.2）を持つ。`Invalidate` で世代が進んだチャンクは、次に読まれたときに「要求あり」になる（規則 3 の失敗を除く）。ワーカーはブロックをその場で書き換える。書く前と後にブロックの版を奇数・偶数に進め（seqlock）、読む側は読む前と後に版を読む。違うか奇数なら、そのチャンクを暫定として扱う。ブロックは `Dispose` まで解放しないので、読む側が解放済みのメモリを読むことはない。`Dispose` と読み出しの並行は、列と同じく契約で禁じる
- **失敗**: チャンクを読む中の例外は、そのチャンクを「失敗」にする（規則 3。失敗し続ける仕事を毎フレーム積まない）。`Fault` は最初の例外を持ち、`Completion` はその例外で終わる。失敗したチャンクは、問い合わせでは暫定（チャンクの統計）で答える
- **`WhenComplete()`**（internal、行 G1）: ヘッドレスの描画が、`Invalidate` の後の作り直しまで待つための口である（§4.8）。`IsComplete` が真なら終わった `Task` を返す。偽なら、世代の古いチャンクをすべて「要求あり」にしてワーカーを起こし（未構築のチャンクは、要求しなくてもワーカーが位置の順に作る。失敗したチャンクは `Fault` で待ちを終える）、チャンクが「できた」になるたびに `IsComplete` を確かめ、真になったときに終わる `Task` を返す。呼ぶ前にすでに `Fault` があれば、その例外で終わった `Task` を返す（失敗したチャンクは規則 3 で要求しても積まれないので、待てば終わらない）。待っている間に `Fault` が立つか、待つチャンクが「失敗」になったら、その例外で終わる。`Dispose` されたら `ObjectDisposedException` で終わる。同時に何回呼んでもよく、待っている呼び出しは同じ `Task` を受ける。終わっていないときだけ `TaskCompletionSource` を 1 つ確保する（ヘッドレスの経路で、フレームの経路ではない）
- **`GetMinMax(start, length)`**: 区間の誤差のない min / max と `Count`。両端は生データまで降りる。`length` が 0 なら `Count` が 0 の結果を返す。区間の値がすべて NaN なら、`Count` は 0、`Min` と `Max` は `default`、`HasNaN` は真（`ChunkStats<T>` と同じ）。区間が列の外なら `ArgumentOutOfRangeException`。M4 も同じ誤差のない問い合わせを使い、min / max の要素の位置も求める

### 3.4 空間タイル索引（散布）

X が単調でない列（散布図）では、点を空間の順に並べ直した写しと、四分木の表と、密度タイルを作る（要件 D-4・R-3）。行 C3a が写し・表・問い合わせを、行 C3b が密度タイルを作る。point の Geom、密度と生の点の切り替え、GPU への常駐、ヒットテストの配線は行 R3a〜R3d3 で作る（Issue #401 の決定 1、Issue #431、Issue #499。§5.5.2）。

**型と持ち主**（行 C3a）。索引は列とは別のオブジェクトで、ワーカー（§8.1）が作る。型は internal で、行 R3a でも公開しない（使い手は Core の中だけである。Issue #431。試験と `HyperPlot.DataPath` は `InternalsVisibleTo` で使う）。internal の間は、不変条件 12（§11）の公開の契約に当たらない。`SpatialRect` は 2 次元の矩形なので、公開するときは不変条件 12 の抽象に合わせる。

```csharp
public sealed class PlotWorkerPool
{
    internal SpatialIndex BuildSpatialIndex<TX, TY>(Column<TX> x, Column<TY> y, in SpatialIndexInput input)
        where TX : unmanaged, INumber<TX> where TY : unmanaged, INumber<TY>;
    internal SpatialIndex BuildSpatialIndex<TX, TY>(Column<TX> x, Column<TY> y, in SpatialIndexInput input,
        SpatialIndexTuning tuning, SpatialCopyAllocator allocator)          // 試験と計測の口（下の「試験と計測の口」）
        where TX : unmanaged, INumber<TX> where TY : unmanaged, INumber<TY>;
}

internal readonly record struct SpatialIndexInput
{
    public required RowRange Rows { get; init; }        // 索引に入れる行の範囲。RowRange.All は列の全体
    public IScale? XTransform { get; init; }            // null は変換なし（linear と time）
    public IScale? YTransform { get; init; }
    public ScaleRange? XRange { get; init; }            // スケールの空間の範囲（原点と差、§3.6）。null は有限な値の範囲
    public ScaleRange? YRange { get; init; }
    public string? TempFolder { get; init; }            // 一時ファイルのフォルダ。null は Path.GetTempPath()
}

internal abstract class SpatialIndex : IDisposable
{
    public Column X { get; }
    public Column Y { get; }
    public SpatialIndexInput Input { get; }
    public long Version { get; }                        // スナップショットを公開するたび、密度タイルを付けるたびに増える
    public bool IsComplete { get; }                     // 最後の段まで、列の今の版でできている
    public Task Completion { get; }                     // 状態が初めて「完了」になったとき
    public Exception? Fault { get; }                    // 構築の中で起きた最初の例外
    internal Task WhenComplete();                       // IsComplete が真になったら終わる（§4.8 のヘッドレスの待ち方）
    public SpatialSnapshot Acquire();                   // 今のスナップショットを借りる。確保も待ちもしない
    public void Dispose();
}

internal abstract class SpatialSnapshot
{
    public SpatialStage Stage { get; }                  // None（まだ何もない）・Coarse（1 段目）・Full（2 段目）
    public bool IsProvisional { get; }                  // 暫定（下の「暫定」）
    public long PointCount { get; }                     // 索引に入った点の数
    public long ExcludedCount { get; }                  // 変換した値が有限でなく、索引に入れなかった点の数
    public ScaleRange XRange { get; }                   // 格子を張った x の範囲。その原点が x の差の基準になる（§3.6）
    public ScaleRange YRange { get; }
    public ReadOnlySpan<long> CoarseDensity { get; }    // 水準 8 の 256 × 256 の点の数（行優先、y × 256 + x）。Stage が None のときは空
    public DensityTiles? Tiles { get; }                 // 行 C3b で足す。付く前は null
    public SpatialCount Count(in SpatialRect rect, int maxLevel);
    public int GetCells(in SpatialRect rect, int maxLevel, Span<SpatialCell> destination);
    public void ReadPoints(long first, Span<double> x, Span<double> y, Span<long> rows);
    public void Release();                              // Acquire で借りたものを返す
}

internal readonly record struct SpatialRect(double XMin, double XMax, double YMin, double YMax);   // スナップショットの原点からの差
internal readonly record struct SpatialCount(long Inside, long Touching);
internal readonly record struct SpatialCell(ulong Code, int Level, long First, long Count, SpatialCellKind Kind);
internal enum SpatialStage { None, Coarse, Full }
internal enum SpatialCellKind { Inner, Leaf, CoincidentLeaf, CappedLeaf }
```

- `BuildSpatialIndex` はすぐに返り、構築をワーカーに積む。引数の誤りはその場で投げる: 列が null なら `ArgumentNullException`、2 つの列の長さが違う・`Rows` の `Start` が負か `End` より大きい・渡した範囲の `Lower` か `Upper` が有限でないか `Lower` が `Upper` より大きいなら `ArgumentException`、プールが破棄済みなら `ObjectDisposedException`。この順に確かめる。一時ファイルを作れない、メモリを確保できないといった構築の中の失敗は投げずに `Fault` に入れる（下の「失敗」）
- **入力と鍵**（決定 4）: 索引を決めるのは、x と y の列、それぞれの変換、範囲、行の範囲である。変換は索引の入力なので、linear と time（どちらも変換なし）は同じ索引を使える。変換が同じかどうかは、今のコンパイル（`PlotPlan` の軸の比べ方）と同じく参照で比べる。行 R3a は索引を使い回さない（部分の計画が自分の索引を持つ。§5.5.2 の「索引の持ち主」）
- **追記する列は対象外**（決定 6）: 索引は、構築を始めたときの `Rows.EndIn(列の長さ)` までの行を持つ。伸びる表の point の層は、行が増えたら索引を作り直す（§4.8 の「伸びる表」）。索引への追記は v1 で作らない（§3.5、要件 §7）。要素の索引（行 R3e3）も同じ約束で、伸びる表の層は、行数の変わらない写し（§4.8 の「ピン」）の列を渡す。伸びている列をそのまま渡すと、列の長さを比べる間に行が増え、長さの違いとして例外になりうる
- **破棄の順**: 索引は列より先に破棄する。構築中の索引は列のチャンクを読むので、列を先に破棄すると、ネイティブとメモリマップのストレージでは列の契約（§3.1、`Dispose` と読み出しを並行させない）を破る。借りたスナップショットは列を読まない
- **`IScale` を呼ぶスレッド**: 構築は `IScale.Forward` をワーカーのスレッドから呼び、複数のワーカーが同時に呼ぶ（1 回に最大 `RowsPerUnit` 個の値）。組み込みの変換（log・symlog・pow）は状態を持たない。利用者の `IScale` は、今の XML ドキュメントでは「描くスレッドだけが呼ぶ」としているので、行 C3a で「散布の索引を作るときは、ワーカーのスレッドから同時に呼ぶ。`Forward` は複数のスレッドから同時に呼べること」に書き換える。`Inverse` は索引からは呼ばない。`Forward` が投げた例外は構築の失敗になる
- **試験と計測の口**: `BuildSpatialIndex` のもう 1 つの多重定義は、構築の定数の `SpatialIndexTuning`（`LeafCapacity`・`RowsPerUnit`・`TableShare`、カウンタを 8 バイトにする行の数 `WideRows`、仕事が終わるたびにその仕事と時間を受け取る `JobEnded`）と、写しの置き場所を作る `SpatialCopyAllocator` を受け取る。引数が 3 つの口は、この口を既定の値（下の「定数」）と、下の「置き場所」の規則で呼ぶ。この口は、範囲の検査の後、プールの破棄の検査の前に、`RowsPerUnit` が 2^20 以下の 2 の冪でなければ `ArgumentException` を投げる。試験はほかに、索引の状態（`State`）、表の行（`SpatialSnapshot.Rows`）、スナップショットを解放したか（`IsFreed`）、作業用の領域の大きさ、写しを閉じたかを、internal のメンバーで読む

**格子と符号**（決定 4・8）。

- **スケールの空間**: 量子化はスケールの空間の値で行う。変換がある軸は、列の値を `double` にして `Forward` に通す。写しに入れる値は、変換がない軸では列の型のまま、変換がある軸では `float` の列なら `float`、ほかは `double` である（決定 9）。符号は、写しに入れる値（変換の後、その型に丸めた値）から作る。有限かどうかと、範囲の最小と最大も、写しに入れる値で決める。写しの値から符号を計算し直しても同じセルになる
- **有限でない値**: 写しに入れる x か y が有限でない（NaN・±∞）点は、数え上げと書き込みで読み飛ばす。数にも写しにも入れず、1 回目の数え上げで数だけを `ExcludedCount` に持つ。変換のある `float` の列では、`Forward` の結果が `double` で有限でも、`float` に丸めると ±∞ になる点がある（k = 2 の pow で 1e30 は 1e60 になり、`float` の最大の約 3.4e38 を超える）。この点も有限でない点として読み飛ばす。範囲を引数で渡したときも、±∞ は端のセルに入れずに読み飛ばす
- **範囲と原点**（§3.6、不変条件 6）: 軸ごとの範囲は `ScaleRange`（`long` の原点、下端の差、上端の差）で持つ。引数で渡されなければ、その軸の写しに入れる値のうち、有限なものの最小と最大から作る。相手の軸の値が有限でないために読み飛ばす点の値も、範囲には入れる（変換のない軸はチャンクの統計から範囲を作るので、点ごとに相手の軸を見ない）。変換のない整数の列（`long`・`int`・`byte`）の軸は `ScaleRange.FromInteger(最小, 最大)` で、原点は最小である。ほかの軸は `ScaleRange.FromDouble(最小, 最大)` で、原点は ⌊最小⌋ を `long` に収めた値である。有限な値が 1 つもない軸（n = 0 のときを含む）の範囲は、原点 0、下端の差 0、上端の差 0 にする（下の hi = lo の軸）。範囲の外の有限な点は端のセルに入れる
- **差**: 点の値は、その軸の原点からの差 d(v)（`ScaleSpace.Difference`、§3.6）にしてから量子化する。変換のない `long` の列は `Int128` で引くので、2026 年の .NET のティック（約 6.39e17）のように 2^53 を超える値でも、1 ティック違う点の差は 1 違う。変換のある軸は、値を原点 0 の `double` にしてから変換するので、変換の前に丸まる（§4.2 の「原点」と同じ）。以下、v は点の差 d(v)、lo と hi は範囲の下端と上端の差である
- **量子化**: 軸ごとに g = ⌊(v − lo) / (hi − lo) × 2^32⌋ を `double` で計算し、[0, 2^32 − 1] に収める（v = hi は 2^32 − 1 になる）。hi = lo の軸は g = 0 とする。hi − lo が `double` で有限にならない範囲（`-double.MaxValue` から `double.MaxValue` など）は、v・lo・hi をそれぞれ 2 で割ってから同じ式で計算する。割った値の差は `double.MaxValue` 以下で、有限である。どちらの式も v について単調（v1 ≤ v2 なら g1 ≤ g2）なので、値の矩形は格子の矩形に写る。問い合わせは、矩形の端を同じ式で格子に写して比べる。索引の範囲は、§4.8 の「範囲の幅」の不変条件（domain とビュー範囲の幅が有限）の外にあり、2 で割る式は残す（Issue #403）。散布の層は索引に範囲を渡さず、索引は列の値の最小と最大から範囲を作るので、domain を `WithDomain` で狭く与えた層でも、値に −`double.MaxValue` と `double.MaxValue` を持つ列の索引は、幅が ∞ の範囲になる。範囲を渡したときも、確かめるのは端が有限で `Lower` が `Upper` 以下であることだけで、幅は確かめない
- **符号**: x と y の g のビットを交互に並べた 64 ビットの Morton 符号（`ulong`、Z 順。y のビットが上）を点の鍵とする。水準 L のセルは符号の上位 2L ビットで決まり、水準 0 が全体、水準 8 が 256 × 256、水準 32 が格子の 1 目である
- **3 次元への備え**（§13.1）: 量子化・符号・数え上げ・表・写しへの書き込みは、次元の数 D を引数に取る共通の部品にする。軸あたりのビットは ⌊64 / D⌋（2 次元で 32、3 次元で 21）、セルの子は 2^D 個（4、8）、1 回目の数え上げの水準は ⌊16 / D⌋（8、5）、1 回の走査で降りる水準は最大 ⌊8 / D⌋（4、2）である。写しは D 本の値の列と元の位置を持つ。以下は 2 次元で書く。3 次元の索引（八分木と代表の点、§13.3）は行 K2 で作り、行 C3a は D = 3 の部品を試験する（§10）

**構築の段**（決定 5・8・11）。構築は次の段を上から順に進む。以下、n は行の範囲の行の数（`Rows.EndIn(列の長さ)` の長さ）である。

| 段 | すること | 仕事の分け方 |
| --- | --- | --- |
| 確保 | 写しの全体（n 行分）と、数え上げの作業用の領域を確保する。n = 0 なら写しを作らない。足りなければここで失敗する（決定 13） | 1 つの仕事 |
| 範囲 | 軸ごとに有限な値の最小と最大を求める。範囲を引数で渡した軸では行わない | 単位ごと |
| 数え上げ 1 回目 | 水準 8 のセル（65,536 個）ごとに、点の数と、符号の最小と最大を求める | 単位ごと |
| 粗い公開 | グループのカウンタを足して水準 0〜8 の点の数を作り、1 段目のスナップショットを公開する | 1 つの仕事 |
| 数え上げの繰り返し | 点の数が `LeafCapacity` を超えるセルを分けて数える。分けるセルがなくなるまで走査を繰り返す | 単位ごとと、走査ごとに 1 つの仕事 |
| 表 | 葉ごとに、写しの中の範囲を決める | 1 つの仕事 |
| 書き込み | 各点の x、y、元の位置を、その点の葉の範囲に書く | 単位ごと |
| 確定の公開 | 2 段目のスナップショットを公開する | 1 つの仕事 |
| 密度タイル（行 C3b） | 密度タイルを作り、同じスナップショットに付ける | 単位ごとと、1 つの仕事 |

- 段の順は決定 15 による。決定 8 のとおり、数え上げを葉が決まるまで繰り返してから 1 回で書くので、表は書き込みの前にでき、葉までの並べ直しは書き込みに含まれる。決定 11 がはじめに書いた並び（書き込みの後に葉までの並べ直しと表）は、決定 15 で直した
- **点のない索引**: n = 0（空の行の範囲、長さ 0 の列）の構築も、同じ段を同じ順に進む。確保の段は写し（一時ファイルもネイティブのブロックも）を作らず、走査の段は単位を持たない。粗い公開と確定の公開は点の数が 0 のスナップショットを公開し、状態は「完了」になる。n > 0 で、有限な点が 1 つもないときは、n 行分の写しを確保し、同じく点の数が 0 のスナップショットを公開する（`ExcludedCount` は n）。どちらも失敗ではない
- **範囲**: 変換のない軸は、チャンクの統計（§3.2）の `Min` と `Max` を使う。統計がないチャンクは統計を計算して列に持たせる。`Min` か `Max` が有限でないチャンクと、行の範囲に一部だけ入るチャンクは、値を走査する。変換のある軸は、すべての値を `Forward` に通し、写しに入れる型に丸めてから比べる（利用者の `IScale` は単調とは限らないので、統計の両端だけを変換しても範囲にならない）
- **数え上げ 1 回目**: カウンタはセルごとに点の数（8 バイト）と符号の最小と最大（16 バイト）である。符号の最小と最大が同じセルは、点がすべて同じ格子の目にある
- **数え上げの繰り返し**: 分けるのは、点の数が `LeafCapacity`（既定 4096）を超え、符号の最小と最大が違うセルである。セルの点がすべて入るいちばん深いセル（符号の最小と最大の共通の上位ビットで決まる）から k 水準だけ降りたセル（水準は 32 まで）を数える。k = ⌈log4(点の数 / `LeafCapacity`)⌉ を 1 以上 4 以下に収めた値で、カウンタは 4^k 個（4 バイト、n が 2^32 以上のときは 8 バイト）になる。走査は、分けているセルごとに、その走査で見た点の符号の最小と最大も求める（16 バイト）。次の走査はこれを使って、同じ目に重なった点のセルを分けるのをやめ、点が初めて分かれる水準から数える
  - 分けているセルの点の数は、いちばん後の走査で数えた数である。走査は、分けているセルを数え始めたセル（上の「いちばん深いセル」）の外にある点を数えない。そこに点があるのは、走査の間に列が変わったときだけである（下の「構築中に列が変わったとき」）
  - 走査は、点ごとに符号で表を降りて、その点の分けているセルを求める。走査の終わりの仕事は、下に分けているセルが 1 つもない分けたセルに、構築の間だけの印を付ける。点は印のあるセルで降りるのをやめ、どのセルにも数えない。印は表の仕事が表に番号を付ける前に消す。深く入れ子になった塊では、走査のたびに降りる水準が増え、降りる時間が走査の時間の多くを占めるためである（1e8 点の塊のある分布で、構築は 13.2〜13.4 秒から 9.5〜9.9 秒になった。`docs/benchmarks/c3a-spatial-index.md`）
  - 一様な 1e9 点では、水準 8 のセルに 1e9 / 65,536 ≈ 15,259 点が入る。15,259 / 4096 ≈ 3.73 なので k = 1 で、水準 9 のセルは約 3,815 点になり、数え上げは 2 回の走査で終わる
  - 走査のたびに、まだ分けるセルは少なくとも 1 水準深くなり、水準は 32 までなので、数え上げの走査は多くても 1 + 24 = 25 回である
- **葉**: 表のセルは、点の数が `LeafCapacity` 以下なら葉である。点の数が `LeafCapacity` を超えるのに葉になるのは 2 つの場合で、点がすべて同じ格子の目にある場合（同じ位置の点の葉、`CoincidentLeaf`、決定 8）と、表の行の上限で分けられなかった場合（上限で止まった葉、`CappedLeaf`、下の「表の上限」）である。点の数が `LeafCapacity` を超える水準 32 のセルは、点がすべて同じ目にあるので、いつも前者になる。まとめると、分けたセル（`Inner`）・同じ位置の点の葉・上限で止まった葉は点の数が `LeafCapacity` を超え、ほかの葉（`Leaf`）は `LeafCapacity` 以下である
- **表**: 1 行は 32 バイト（符号 `ulong`、写しの中の先頭 `long`、点の数 `long`、最初の子の行 `int`、水準 `byte`、種類 `byte`、詰め 2 バイト）である。分けたセルの 4 つの子は、表の連続した 4 行に符号の順で並べ、点のない子も行を持つ。葉の写しの中の先頭は、葉を符号の順に並べたときの点の数の累積である。Morton 順なので、分けたセルの範囲は、子の範囲をつないだ連続した範囲になる。点が 1 つもない索引の表は、根の 1 行（水準 0 の葉、点の数 0）である
  - 一様な 1e9 点では、葉は水準 9 の 262,144 個、分けたセルは水準 0〜8 の (4^9 − 1) / 3 = 87,381 個で、表は 349,525 行 × 32 B = 11,184,800 B（約 11.2 MB、`float` の x, y の元データ 8 GB の 0.14 %）になる
- **表の上限**（決定 14）: 上限を置かないと、深く入れ子になった塊のデータで、表は 1 + 4 × 32 × n / `LeafCapacity` 行（1 点あたり約 1 バイト、`float` の x, y の 12.5 %）まで増え、P-8 の 10 % に収まらない。そこで表の行の数を `MaxTableRows` = max(1, ⌊`TableShare` × 元データのバイト数 / 32⌋) 以下にする。元データのバイト数は n × (x の要素の幅 + y の要素の幅)、`TableShare` は 0.02（2 %）で、1e9 点の `float` の x, y では ⌊0.02 × 8e9 / 32⌋ = 5,000,000 行（160 MB）である。数え上げの走査の後で子の 4 行を足すと上限を超えるときは、その走査で新しく分けるセルを浅い水準から（同じ水準では符号の順に）上限まで分け、残りを上限で止まった葉にして、数え上げを終える。表の行は浅い水準から作るので、上限で止めた表の行は、上限のない表の先頭の行と同じセルである。上限のない表で分けたセルのうち、子の行が上限に入らなかったものが上限で止まった葉になる（`MaxTableRows` が 350 の試験では 349 行。分けると 4 行増えるため）。一様なデータの表は多くても n / 768 行（葉が 1,024 点を少し超えるとき。葉 n / 1,024 個の 4/3 倍）で、`float` の x, y の上限 n / 200 行に届かない。`TableShare` の値と、上限に届くデータがあるかは、行 C3a が 2 種類の分布で測って確かめる（§9）
- **書き込み**: 各点の符号から表を降りて葉を求め、その葉の中の自分のグループの位置に x、y、元の位置を書く。符号から葉を引くときは、水準 8 のセルごとに持つ表の行の番号（65,536 個 × 4 B = 262,144 B）から降りる

**グループと単位**（決定 11）。

- 走査の段は、行の範囲を `RowsPerUnit`（16,384 行）の単位に分ける。`RowsPerUnit` は 2^20 以下の 2 の冪から選ぶ。単位の境界は行の番号で `RowsPerUnit` の倍数に置くので、チャンクの境界（2^20 行ごと）はいつも単位の境界になり、単位はチャンクをまたがない。1 つの単位が 1 つの仕事で、数え上げの単位の時間を 1 チャンクのピラミッドの構築（762 µs、`docs/benchmarks/b1-data-layer.md`）と同じ程度に抑える。行 C3a の計測で 16,384 にした。1e9 点で、数え上げの単位は中央値 0.21〜1.49 ms、書き込みの単位は写しの離れた場所に書くので 4.1〜8.6 ms で、構築の全体の時間は 16,384 から 1,048,576 のどれでも変わらなかった（`docs/benchmarks/c3a-spatial-index.md`、`docs/adr/0001-spatial-index-build-time.md`）
- 単位を、行の順に `GroupCount`（8）個のグループに分ける。グループ i は、単位の数を U として ⌊i × U / 8⌋ 番目から ⌊(i + 1) × U / 8⌋ − 1 番目までの単位を持つ。グループは自分の単位を行の順に 1 つずつ進め、1 つのグループを同時に進めるワーカーは 1 つである（グループごとのフラグを比較交換で取る）。構築は、行を単位に分ける前からワーカーに見える（`Dispose` が写しを見つけられるように、確保の仕事の初めに置く）。そこで、グループは取れる単位がない状態で始まり、段が始まるまで単位を渡さない。カウンタと作業用の領域はグループごとに持つので、ワーカーどうしは同じカウンタに書かない。1 つの索引を同時に進めるワーカーは多くても 8 つである。8 は、要件 P-15 の計測の条件のワーカーの数である
- **ワーカーの数によらない写し**: 表を作るとき、葉ごとに、グループごとの点の数を持つ。書き込みでは、グループ g の点を、その葉の中で g より前のグループの点の後ろに書く。グループの中は行の順に進むので、葉の中の点は元の行の順に並ぶ。同じ入力からは、ワーカーの数にも仕事の順にもよらず、同じ表と同じ写しができる
- 1 つの仕事で行う段（確保、粗い公開、走査ごとのカウンタの足し合わせ、表、確定の公開）は、単位に分けない。その時間は行 C3a で段ごとに測る（§9）。フレームの仕事は、索引の仕事より先に取る（§8.1）

**写しと置き場所**（決定 2・3・9・13）。

- **写し**: x の値、y の値、元の位置の 3 つの領域を、それぞれ 64 バイト境界に置く。値はスケールの空間の値である（型は上の「スケールの空間」）。元の位置は行の範囲の先頭からの行の数（行 − `Rows.Start`）で、n が 2^32 以下なら `uint`（4 バイト）、超えれば `long`（8 バイト）で持つ。領域を分けるのは、密度タイルの構築と行 R3a の描画が x と y だけを読み、元の位置の領域（1e9 点で 4 GB）に触れずに済むようにするためである
  - 大きさは n × (x の幅 + y の幅 + 元の位置の幅) バイトで（一時ファイルでは、各領域の先頭を 64 の倍数のバイトに置くので、これより 126 バイトまで大きい。70,001 点の `float` の x, y で 840,132 バイト）、1e9 点の `float` の x, y（変換なし）では 1e9 × (4 + 4 + 4) = 12 GB（元データの 150 %、要件 P-8 の例外）になる。`float` の列に変換があるときも同じである。`float` のほかの型の列に変換があると、その軸は `double` の 8 バイトになる
  - 有限でない点は写しに入らないので、使うのは先頭の `PointCount` 点分である
  - n = 0 の索引は写しを持たず、一時ファイルもネイティブのブロックも作らない。大きさ 0 の写像は作れない（長さ 0 のメモリマップの列がビューを持たないのと同じである）。空のファイルに大きさ 0 を渡した `MemoryMappedFile.CreateFromFile` は `ArgumentException` を投げ（下の「確かめたこと」）、`posix_fallocate` は 0 以下の大きさに `EINVAL` を返す（man-pages の `posix_fallocate(3)`）
- **置き場所**: x か y のどちらかが `ColumnStorageKind.MemoryMapped` の列なら、一時ファイルのメモリマップに置く。どちらもマネージド配列かネイティブメモリなら、`NativeMemory.AlignedAlloc`（64 バイト境界）の 3 つのブロックに置く
- **一時ファイル**: `TempFolder`（既定は `Path.GetTempPath()`）に `hyperplot-<GUID>.tmp` を作り、全体を 1 つのビューで写像する。作るときに全体の大きさを確保し、プロセスが落ちても残らないようにする。OS ごとに方法が違う
  - **Windows**: `FileStream` を `FileMode.CreateNew`・`FileAccess.ReadWrite`・`FileShare.None`・`FileOptions.DeleteOnClose`・`PreallocationSize`（全体の大きさ）・`BufferSize` 0（写しには写像を通して書くので、`FileStream` の書き込みの緩衝は持たない）で開き、`MemoryMappedFile.CreateFromFile(FileStream, null, 大きさ, MemoryMappedFileAccess.ReadWrite, HandleInheritability.None, leaveOpen: true)` で写像する。`DeleteOnClose` は `FILE_FLAG_DELETE_ON_CLOSE` で、ファイルはすべてのハンドルが閉じた直後に消える（Microsoft Learn の `CreateFileW`）。プロセスが止められたときも OS がハンドルを閉じる。`PreallocationSize` は `SetFileInformationByHandle`（`FileAllocationInfo`）を呼び、空きが足りないとき（`ERROR_DISK_FULL`）は .NET がファイルを消して `IOException` を投げる（dotnet/runtime v10.0.0 の `SafeFileHandle.Windows.cs`）
  - **Linux**: `FileMode.CreateNew` で開き、直後に `File.Delete` で名前を消してから、ファイルの大きさ分のブロックを確保し、同じ `FileStream` から写像する。確保は、まず `fallocate(fd, 0, 0, 大きさ)` を 1 回呼ぶ（`EINTR` なら呼び直す）。ファイルシステムが対応せず `EOPNOTSUPP` で失敗したときだけ、`posix_fallocate` を 1 MB（`ReservePiece`）ずつ呼び、呼ぶ前ごとに構築が止まったかを確かめる。止まっていれば、`OperationCanceledException` を投げてファイルを閉じる。構築を止めた側が後を片づけるので、この例外は `Fault` に入らない。.NET の `PreallocationSize` は使わない。Linux では `fallocate(fd, FALLOC_FL_KEEP_SIZE, …)` を呼び、`ENOSPC` と `EFBIG` のほかの失敗を無視するので（v10.0.0 の `SafeFileHandle.Unix.cs` の `Init` と `pal_io.c` の `SystemNative_FAllocate`）、`fallocate` のないファイルシステムでは確保されないまま進むためである。`FileOptions.DeleteOnClose` も使わない。Unix ではハンドルを解放するときに .NET が名前を消すので（同じファイル）、プロセスが止められると残るためである。`fallocate` と `posix_fallocate` は、成功すれば、その範囲への後の書き込みが空きの不足で失敗しないことを保証する（man-pages の `fallocate(2)` と `posix_fallocate(3)`）。ほかの失敗は、その番号を持つ `IOException` にする（`ENOSPC` のほか、musl でファイルシステムが対応しないときの `posix_fallocate` の `EOPNOTSUPP` を含む）。確保しないで写像に書くと、空きがなくなったときにプロセスが終わる。glibc の `posix_fallocate` は、`fallocate` のないファイルシステムでは、ブロックごとに 1 バイトを書いて確保する。同じ文書の CAVEATS は、この手順を効率が悪いとしている。WSL2 の 9p（`/mnt/c`）では、12 GB の確保に 17.4 分、1 MB あたり 67〜87 ms かかった（ext4 は `fallocate` の 1 回で 3〜15 ms。`docs/benchmarks/c3a-spatial-index.md`）。1 回の呼び出しで確保すると、`Dispose` はその終わりまで待つ。1 MB ずつに分けたのはこのためである（`docs/adr/0001-spatial-index-build-time.md`）。このファイルシステムでは、確保が終わるまで、索引は空のスナップショットのままである
  - `fallocate` と `posix_fallocate` は `[LibraryImport("libc")]` で呼ぶ。`HyperPlot.Core` の最初の P/Invoke で、引数はファイルのハンドルと整数だけである（`.cursor/rules/interop.mdc`）。`fallocate` は失敗の番号を `errno` に置くので `SetLastError = true` で受け取り、`posix_fallocate` は番号を戻り値で返す。呼ぶスレッドに条件はなく、確保の仕事のワーカーが呼ぶ
  - **ほかの OS**（macOS）: 一時ファイルは行 P2 で作る。それまで、メモリマップの列の索引を作ると `PlatformNotSupportedException` が `Fault` に入る。ネイティブメモリの置き場所は OS によらない
  - 確かめたこと（2026-11-10）: Windows 11（ビルド 26300）と .NET 10 で、上の開き方の 64 MB のファイルは `Process.Kill` の後に残らず、空きより 16 GB 大きい `PreallocationSize` は `IOException` になってファイルを残さなかった。同じ開き方の空のファイルに大きさ 0 を渡した `MemoryMappedFile.CreateFromFile` は、`ArgumentException` を投げた（.NET 10.0.14）。WSL2（ext4 と 8 MB の tmpfs）と .NET 8 で、上の手順のファイルは `kill -9` の後に残らず、8 MB の tmpfs に 64 MB を求めた `posix_fallocate` は 28（`ENOSPC`）を返し、確保しないで写像に書いたプロセスは終了コード 134 で終わった。行 C3a は、子プロセスを止める試験を両方の OS の CI で回す（§10）
  - 次の起動で残ったファイルを探して消す処理は持たない。ライブラリは、自分が今作ったファイルのほかを消さない（決定 13）

**メモリ**（決定 2、要件 P-8）。

| もの | 大きさ | 一様な 1e9 点の `float` の x, y | いつまで持つか |
| --- | --- | --- | --- |
| 写し | n × (x の幅 + y の幅 + 元の位置の幅) | 12 GB | スナップショットが解放されるまで |
| 表 | 行の数 × 32 B。行の数は `MaxTableRows` 以下 | 11,184,800 B（上限は 160 MB） | 同上 |
| 密度タイル（行 C3b） | 下の「密度タイル」。表との合計が元データの 10 % 以下 | 97,822,720 B（ブロックの最大を含む。Issue #572） | 同上 |
| 水準 0〜8 の点の数 | 87,381 × 8 B = 699,048 B（n によらない） | 699,048 B | 同上。行 R3d3 から、確定のスナップショットの公開まで（下の「粗い点の数を捨てる」） |
| エンコードの写し（行 R3d2） | 層ごとに n × 4 B（色の番号・形・大きさを 1 つに詰める）。値かスケールが 1 度でも変わった層は、作り直しに使い回す分がもう 1 つ | 4 GB（使い回す分があれば 8 GB） | 層のエンコードの `Dispose` まで。変わったら入れ替える（§5.5.2 の「行 R3d2 のエンコードの列」） |
| 平均の色のタイル（行 R3d2） | 1 タイル 65,552 B。描かない点があれば、さらに 16,384 × 1〜8 B。上限は、表と密度タイルとの合計で x・y・色の列の 10 % | `docs/benchmarks/r3d2-encoding.md` | エンコードの写しと同じ |
| 1 回目のカウンタ | 65,536 × 24 B × 8 グループ = 12,582,912 B（n によらない） | 12,582,912 B | 数え上げの終わりまで |
| 繰り返しのカウンタ | 1 回の走査で 256 × n / `LeafCapacity` バイト未満 | 62,500,000 B 未満 | その走査の終わりまで |
| 分けているセルの記録と並び | 248 × n / `LeafCapacity` + 56 バイト以下 | 60,546,931 B 以下 | 数え上げの終わりまで |
| 葉ごとのグループの点の数 | (点のある葉の数 + 1) × 8 グループ × 2 つ（書く位置と終わり）× 4 B。表の大きさの 2 倍 + 64 B 以下 | 262,145 × 64 B = 16,777,280 B | 書き込みの終わりまで |
| グループの作業用の領域 | 65,536 × 8 B × 3（変換した x と y、符号）× 8 グループ = 12,582,912 B | 12,582,912 B | 構築の終わりまで |

- 繰り返しのカウンタの上限: 分けるセルは点の数が `LeafCapacity` を超え、互いに重ならないので、n / `LeafCapacity` 個より少ない。セルのカウンタは 4^k 個で、k < log4(点の数 / `LeafCapacity`) + 1 なので 4 × 点の数 / `LeafCapacity` 個より少なく、合計は 4 × n / `LeafCapacity` 個より少ない。1e9 点では 4 × 1e9 / 4096 ≈ 976,563 個より少なく、976,563 × 4 B × 8 グループ ≈ 31.25 MB である。符号の最小と最大は、1e9 / 4096 ≈ 244,141 個 × 16 B × 8 グループ ≈ 31.25 MB より少ない。合わせて 256 × n / `LeafCapacity` = 62,500,000 B より少ない。n が 2^32 以上のときは、カウンタと葉ごとの点の数が 8 バイトになる。数が前もって決まらない作業用の領域（表、分けているセルの記録、葉ごとの点の数）は、足りなくなったら 2 倍に広げる
- **P-8 の確かめ方**: 表と密度タイルの合計が元データのバイト数の 10 % 以下であることを、行 C3a（表）と行 C3b（合計）の試験と計測で確かめる（§9・§10）。水準 0〜8 の点の数（699,048 B）は n によらない固定の大きさなので、割合には入れずに別に書く（1e9 点の `float` の x, y で 0.0087 %）。表の根の 1 行（32 B）も n によらず持つ。元データが 320 B より小さい索引（n = 0 を含む）では、この 1 行が 10 % を超える。そこで割合は、元データが 320 B 以上の索引で確かめる。作り直しの間は、古いスナップショットと新しい写しの両方を持つ（決定 6）
- **エンコードの写し**（行 R3d2、Issue #499 の決定 15・22）: エンコードの列（色・大きさ・形）を元の位置で Morton 順に並べ直した写しも、x と y の写しと同じく要件 P-8 の写しの例外である。10 % には入らない。1 点の色・形・大きさを 4 B に詰めるので（§5.5.2 の「行 R3d2 のエンコードの列」、Issue #499 の決定 33）、列の数によらず 1 点 4 B で、1e9 点の `float` の x, y（元データ 8 GB）に対して 4 GB、50 % になる。置き場所は索引の写しと同じである（写しが一時ファイルにあれば一時ファイル、ネイティブメモリならネイティブメモリ）。平均の色のタイル（同じ節）は、表と密度タイルと合わせて 10 % に入れる。このとき元データには、x と y のほかに色の列も数える（決定 31）。色の列が x か y と同じ列なら 1 度だけ数える。カテゴリごとの密度のタイル（行 R3d1・R3d3）は、表と密度タイルと同じく 10 % に入れる
- **粗い点の数を捨てる**（行 R3d3、Issue #499 の決定 14）: 水準 0〜8 の点の数（699,048 B）は、確定のスナップショットを公開するときに捨てる。行 R3d3 では 1 つの層がパネルごとに索引を持ち、パネルは 256 まであるので、残すと 256 × 699,048 B ≈ 179 MB になる。今のコードが粗い点の数を読むのは、スナップショットが `Full` でないときだけである（`SpatialSnapshot.Count` は `Full` なら表を数える。`IndexedPointPlan` が粗い密度を描いて `ResidencyCache.RequestCoarseDensity` に渡すのは、`Stage` が `Full` でないときだけ）。行 R3c の粗い密度のヒットテスト（§6.3）も、索引ができる前だけである。行 R3d3 の実装は、確定の後に読む所がないことを確かめてから捨てる

**状態と公開**（決定 5・6・11）。索引は次の状態を 1 つ持ち、状態の書き換えは比較交換（CAS）で行う。

| 状態 | 意味 |
| --- | --- |
| 構築待ち | 構築が積まれていて、まだどのワーカーも始めていない（最初の構築と作り直し） |
| 数え上げ | 確保から表までの段を進めている |
| 書き込み | 書き込みと確定の公開の段を進めている |
| 密度タイル | 確定のスナップショットを公開した後、密度タイルを作っている（行 C3b から） |
| 完了 | 最後の段まで終わった |
| 失敗 | 構築の中で例外が起きた |
| 破棄済み | `Dispose` された |

- 規則 1: 1 つの索引で同時に進む構築は 1 つである。ワーカーは、状態を「構築待ち」から「数え上げ」へ CAS で替えられたときだけ構築を始め、始めに x と y の列の `Version` を記録する。段の中の単位は、その構築が積む。段の最後の単位を終えたワーカー（残りの単位の数を 0 にしたワーカー）が、次の 1 つの仕事を積む。単位が 1 つもない段（n = 0 の走査の段、タイルを持つセルのない密度タイルの段）では、その段の単位を積むはずの仕事が、代わりに次の 1 つの仕事を積む
- 規則 2: 最後の段を終えた仕事は、列の `Version` を読み直す。記録した版と同じなら「完了」にする。違えば（構築中に `Invalidate` が来た）「構築待ち」に戻して自分で積み直す
- 規則 3: 「完了」の索引は、`Acquire` か `WhenComplete()` が、記録した版と列の今の版の違いを見つけたときに「構築待ち」に戻る。CAS で替えられた呼び出しだけがワーカーを起こす。起こすのはフラグを立ててイベントを立てるだけで、確保も待ちもしない（不変条件 3・7）。構築中（数え上げ・書き込み・密度タイル）の索引は、版の違いを見つけても何もしない（規則 2 が見る）
- 規則 4: 「失敗」の索引は、列の版が失敗した構築の記録した版から進んだ後に読まれたときに限り、規則 3 と同じ手順で「構築待ち」に戻る。版の変わらない失敗は積み直さない（失敗し続ける構築を毎フレーム積まない）
- 規則 5: スナップショットの公開は、索引のロックの中で状態を確かめてから行う。「破棄済み」なら公開せず、作ったスナップショットを解放する。`Dispose` は同じロックの中で状態を「破棄済み」にする
- 許す遷移: 構築待ち → 数え上げ（ワーカー）、数え上げ → 書き込み（表の仕事）、書き込み → 密度タイル（確定の公開、行 C3b から）、書き込み → 完了・構築待ち（行 C3a の間。規則 2）、密度タイル → 完了・構築待ち（規則 2）、数え上げ・書き込み・密度タイル → 失敗、完了 → 構築待ち（規則 3）、失敗 → 構築待ち（規則 4）、破棄済みのほかのどの状態からも → 破棄済み。これ以外（たとえば 2 つ目のワーカーが構築を始める、版の変わらない失敗を積み直す、破棄済みの後に公開する）は起きない
- **スナップショット**: 問い合わせに答えるのはスナップショットで、公開した後は書き換えない（密度タイルを 1 度付けることだけが例外）。3 種類ある
  - 空（`Stage` が `None`）: `BuildSpatialIndex` が作る。何も持たない
  - 粗い（`Coarse`、1 段目）: 水準 0〜8 の点の数（87,381 個の `long` の配列。水準ごとに行優先）と、範囲、`PointCount`、`ExcludedCount` を持つ
  - 確定（`Full`、2 段目）: 粗いスナップショットの中身に加えて、表と写しを持つ。密度タイルは、できたときに同じスナップショットに付ける
- **公開の順**: 最初の構築は、空 → 粗い → 確定の順に差し替える。作り直しでは、今のスナップショットが確定なら粗いスナップショットを公開しない。古い確定のスナップショットが、新しい確定ができるまで暫定として答える（決定 6）。差し替えと密度タイルの取り付けのたびに、索引の `Version` を増やす。描く側は `Version` の変化で描き直す
- **参照の数**: 作り直しは写しを新しく作るので、古い写しを読んでいる側がいる間は解放できない。そこで、スナップショットは参照の数を持つ（ピラミッドのその場の書き換えと seqlock は使えない）。索引が今のスナップショットに 1 つ持ち、`Acquire` が 1 つ足し、`Release` が 1 つ引く。`Acquire` は今のスナップショットの数を、0 より大きいときだけ CAS で 1 増やす。0 なら（読んだ直後に差し替えられて解放が始まった）今のスナップショットを読み直す。数が 0 になったスナップショットの写しと表と密度タイルは、ワーカーが解放する（ビューを外しファイルを閉じる仕事を、フレームの経路でしない）。スナップショットは自分の中に待ち行列の節を持つので、解放を積むときに確保しない。プールが破棄済みなら、`Release` を呼んだスレッドが解放する。どちらのときも、一時ファイルのビューを外して閉じるのは .NET のスレッドプールである（下の「寿命」）。借りたスナップショットは、索引が差し替えられても破棄されても、`Release` まで読める。`Acquire` と `Release` は対で呼び、`Release` の後のスナップショットには触らない（XML ドキュメントに書く）
- **暫定**: `IsProvisional` は次のどれかのときに真である（不変条件 4）。`Stage` が `Full` でない。そのスナップショットを作った構築で、写しと数え上げが合わなかった（下の「構築中に列が変わったとき」）。構築の始めに記録した列の版が、列の今の版と違う。3 つ目は読むたびに列の `Version` と比べる
- **`IsComplete`**: 状態が「完了」で、今のスナップショットの記録した版が列の今の版と同じときに真である。`Completion` は、状態が初めて「完了」になったときに終わる
- **構築中に列が変わったとき**（決定 11）: 構築は止めずに最後の段まで走らせる。走査ごとに読む値が違うと、数え上げと書き込みが合わなくなるので、次のように扱う
  - 表を作るとき、葉の点の数の累積が n を超える分は、葉の範囲を n で切る
  - 書き込みで、葉の中の自分のグループの範囲がもう埋まっている点は捨てる
  - 書き込みの後、範囲に空きが残った葉は、空きを直前の書かれた点（写しの先頭に空きがあるときは最初の書かれた点）の写しで埋める。どのセルも連続した範囲のままで、どの位置にも実際の点が入る。1 点も書かれなかったときは、点の数が 0 の表にする
  - 点を捨てたか、空きを埋めたか、範囲を切ったスナップショットは、暫定として公開する。規則 2 が版の違いを見て、続けて作り直す。版が変わらないのに合わなかったとき（利用者が値を書き換えてまだ `Invalidate` を呼んでいない、利用者の `IScale` が同じ値に違う結果を返す）は、列の版が進むまで暫定のままである
- **失敗**（決定 11）: 構築の中の例外（空きの不足の `IOException`、メモリの確保の失敗、利用者の `IScale` の例外、チャンクを読む中の例外）は、その構築を止め、状態を「失敗」にする。公開していない写しはその仕事が解放する。`Fault` は最初の例外を持ち、後の作り直しが成功しても消さない（ピラミッドと同じ）。`Completion` は、終わっていなければその例外で終わる。今のスナップショットは残り、問い合わせには暫定で答え続ける（最初の構築の失敗なら、空か粗いスナップショットのままである）。書き込みで失敗した最初の構築の後の作り直しは、今のスナップショットが粗いので、粗いスナップショットをもう一度公開する（上の「公開の順」）
- **寿命**: 写しの一時ファイルとネイティブのブロックは、構築の確保の段でワーカーが作る（n = 0 なら作らない）。作れなければ「失敗」になる。解放するのは、スナップショットの参照の数を 0 にしたときのワーカー（プールが破棄済みならそのスレッド）である。一時ファイルの写しを解放する側は、領域の番地を消し、ビューを外してファイルを閉じる仕事を .NET のスレッドプールに渡して戻る。この仕事は 1e9 点の写しで 1.3〜2.9 秒かかり（`docs/benchmarks/c3a-spatial-index.md`）、公開していない写しを解放する `Dispose` は UI のスレッドから呼ばれうるためである。ビューは、アクセサの `Dispose` より先に、ビューのハンドル（`SafeMemoryMappedViewHandle`）を閉じて外す。書き込めるアクセサの `Dispose` は、ビューが開いていれば、変えたページをファイルに書き出して終わりを待つ（dotnet/runtime v10.0.0 の `MemoryMappedViewAccessor.cs`。Windows は `FlushViewOfFile`、Unix は `msync` の `MS_SYNC`）。写しは消すファイルなので書き出さない。書き出すと、書き込みの段の途中の 1e9 点の写しで 25〜44 秒かかった。Windows では、ファイルは閉じ終わるまでフォルダに残る。その前にプロセスが終われば、OS が消す（上の「一時ファイル」の `DeleteOnClose`）。確保の途中で失敗した写しは、例外が呼び出し側に届く前に、その場で閉じる。試験と計測は、閉じ終わったときに終わる `SpatialCopy.Closed` の `Task` で待つ。`Dispose` は、処理中の構築を止めてから状態を「破棄済み」にし（どちらも規則 5 のロックの中）、残った仕事を取り下げ、処理中の仕事（多くても 8 つの単位か、1 つの仕事）の終わりを待ち、公開していない写しと作業用の領域を解放し、今のスナップショットの索引の持つ参照を返す。構築を先に止めるのは、処理中の仕事を早く終わらせるためである。途中でやめた単位も段の終わりを数えるので、段の最後の単位がやめると、次の 1 つの仕事が積まれる。構築が止まる前に入っていたワーカーがその仕事を取っても、取った後に構築が止まっているかを確かめ、止まっていれば走らせない（書き終えていない写しを確定のスナップショットとして公開しない。プールの破棄と、ほかの単位の失敗で止まった構築に当たる）。構築を始めるワーカーは、状態を読んでから構築を置くので、その間に始まった破棄は構築を見ない。そこで、ワーカーは構築を置いた後に状態とプールの破棄の印を読み直し、`Dispose` は状態を書いた後にもう一度構築を読む。どちらの書き込みも完全なメモリバリアを伴うので、どちらかが必ず相手を見て構築を止める。書き込みの単位は、`StopCheckRows`（256）行ごとに構築が止まったかを確かめ、止まっていれば残りの行を書かずに終わる。止まった構築は何も公開せず、写しは捨てるので、書きかけのままでよい。確保の仕事は、1 MB ずつ確保する間に同じことを確かめる（上の「一時ファイル」）。終わっていない `Completion` と `WhenComplete()` の `Task` は `ObjectDisposedException` で終わる。破棄の後の `Acquire` は `ObjectDisposedException` を投げる。2 度目の `Dispose` は何もしない。`Dispose` は `Fault` を変えない。`ObjectDisposedException` の `ObjectName` は、`Dispose` の後なら `SpatialIndex`、プールの破棄の後なら `PlotWorkerPool` である。`Dispose` が待つのは処理中の仕事の分で、不変条件 7 の例外である（§8.1）。写しを閉じる時間は待たない。1e9 点で `Dispose` が戻るまでの時間は、構築のどの時点でも 0.01〜6.1 ms だった（`docs/adr/0001-spatial-index-build-time.md`）
- **プールの破棄**: プールが破棄されると、ピラミッドと同じく、プールのすべての索引のうち、`Fault` がまだないものの `Fault` を `ObjectDisposedException` にする（§8.1）。終わっていない `Completion` と `WhenComplete()` の `Task` も同じ例外で終わる。作り直しは行われず、今のスナップショットは残り、状態も変わらない。先に `Dispose` された索引はプールから外れているので、その `Fault` は変わらない
- **`WhenComplete()`**（internal）: ヘッドレスの描画が、`Invalidate` の後の作り直しまで待つための口である（§4.8）。`IsComplete` が真なら終わった `Task` を返す。プールが破棄されていれば、状態と列の版によらず、プールの `ObjectDisposedException` で終わった `Task` を返す。状態が「完了」か「失敗」で列の版が進んでいれば、規則 3・4 のとおり構築を積む。状態が「失敗」で版が進んでいなければ、最後の構築の例外で終わった `Task` を返す（待てば終わらない。`Fault` は最初の例外のままなので、2 度目の失敗の後は `Fault` と違う）。そのほかは、状態が「完了」になるたびに `IsComplete` を確かめ、真になったときに終わる `Task` を返す。待っている間に構築が失敗したら、その例外で終わる。`Dispose` されるか、プールが破棄されたら、`ObjectDisposedException` で終わる。同時に何回呼んでもよく、待っている呼び出しは同じ `Task` を受ける。`Completion` と `WhenComplete()` の `Task` は `TaskCompletionSource`（`TaskCreationOptions.RunContinuationsAsynchronously`）で作り、ワーカーが終わらせる。完了で終わらせるのは、確定のスナップショットを公開した仕事で、その仕事を `JobEnded` に知らせた後である。状態は先に「完了」になるが、`Task` を待った側は、すべての仕事が `JobEnded` に届いた後に動く。続きは .NET のスレッドプールで走り、ワーカーのスレッドでは走らない。終わっていないときだけ `TaskCompletionSource` を 1 つ確保する（ヘッドレスの経路で、フレームの経路ではない）

**問い合わせ**（決定 1・5）。問い合わせは借りたスナップショットに対して行い、確保も待ちもしない。時間は n によらない（不変条件 2・3・7）。

- **矩形**: `SpatialRect` は、そのスナップショットの原点（`XRange.Origin`・`YRange.Origin`）からの差である。ビューの範囲から作るときは、ビューの原点と索引の原点の差を `Int128` で正確に引いてから `double` にする（§3.6 のチャンクの原点と同じ）。作り直しで範囲が変わると原点も変わるので、呼び出し側は借りたスナップショットの原点を使う。端を量子化の式で格子に写し、セルと比べる。端が NaN か、最小が最大より大きい矩形は `ArgumentException`、`maxLevel` が 0 より小さいか 32 より大きいと `ArgumentOutOfRangeException` である。範囲を引数で渡した索引では、範囲の外の点は端の目に入っているので、問い合わせはその点を範囲の端にある点として数える
- **範囲で切る**（行 R3c、Issue #471 の決定 3）: 範囲を索引が自分で求めた軸（軸ごとに決める。Issue #471 の「設計を書きながら決めた細部」。`Input` のその軸の範囲が null。プロットの索引は、行 R3a のとおり範囲を渡さないので、両軸ともこれに当たる）では、`Count` と `GetCells` は、矩形をその軸の範囲（`XRange`・`YRange` の下端と上端の差）で切ってから格子に写す。切った矩形が空なら（矩形の最大が下端より小さいか、最小が上端より大きい）、`Count` は `Inside` 0・`Touching` 0 を、`GetCells` は 0 を返す。その範囲は写しに入れた有限な点の最小と最大なので、範囲の外に点はなく、切っても数える点は変わらない。切らないと、範囲と重ならない矩形の両端が端の目に写り、どれだけ離れていても端の列のセルを数える（行 R3b1 までの形）。範囲を引数で渡した軸は、範囲の外の点が端の目にあるので切らない（上の文のまま）。空のスナップショットは範囲を持たないので、今のまま `Inside` 0、`Touching` n を返す（同じ細部）
- **`Count(rect, maxLevel)`**（矩形の中の点の数）: 根から降り、矩形に完全に入るセルの点の数を `Inside` に足す。矩形に一部だけかかるセルは、葉か水準が `maxLevel` なら点の数を `Touching` に足し、そうでなければ子へ降りる。矩形の中の点の数は `Inside` 以上、`Inside + Touching` 以下である。ここで矩形の中の点は、格子の目が、矩形を格子に写した範囲に入る点である。量子化した目で決めるので、矩形の端の近くの点は、値が矩形の外でも中に数えることがあり、その逆もある。写しは読まない。呼び出し側がセルを 1 画素ほどにする水準を選ぶと、降りるセルは矩形の周の画素の数に比例する。粗いスナップショットは水準 8 までの点の数で同じように答える（`maxLevel` が 8 より大きければ 8 として扱う）。空のスナップショットは `Inside` 0、`Touching` n を返す
- **`GetCells(rect, maxLevel, destination)`**（矩形にかかるセル、半径にかかる葉）: 矩形にかかる点のあるセルのうち、葉か、水準が `maxLevel` のものを、符号の順に `destination` に書く。戻り値は条件に合うセルの数で、`destination` の長さを超える分は書かない（呼び出し側は、持ち続けるバッファを大きくするか、`maxLevel` を下げて呼び直す）。半径にかかる葉は、矩形を [x − rx, x + rx] × [y − ry, y + ry]、`maxLevel` を 32 にして引く。`SpatialCell` の `First` と `Count` は写しの中の範囲である。確定でないスナップショットは 0 を返す（決定 5。呼び出し側は `IsProvisional` で暫定と知る）
- **`ReadPoints(first, x, y, rows)`**（写しの点と元の行）: 写しの `first` 番目から、3 つのスパンの長さ分の点を読む。x と y はスナップショットの原点からの差 d(v) を `double` で、`rows` は元の列の行の番号（元の位置 + `Rows.Start`）で返す。ツールチップの値は、この行で元の列から読む（決定 9）。3 つのスパンの長さが違えば `ArgumentException`、範囲が `PointCount` を超えれば `ArgumentOutOfRangeException`、確定でないスナップショットでは `InvalidOperationException` である。写しは列の型のままなので、変換のない `long` の列でも、差が 2^53 未満なら戻り値に誤りがない（§3.6、不変条件 6）。GPU へ送るための読み出し（`ReadBlock`）は、行 R3a で足す（決定 9、§5.5.2 の「常駐のセルとページ」。`float32` の差でなく、セルの中の整数の位置で書く）。型のままの読み出しは作らない（使い手がない）
- **点の多い葉**: `CoincidentLeaf` と `CappedLeaf` は `LeafCapacity` を超える点を持つ。ヒットテスト（行 R3c、§6.3）は、葉の先頭の `LeafCapacity` 点だけを調べる（決定 8・14）

**密度タイル**（行 C3b、決定 12）。

```csharp
internal sealed class DensityTiles : IDisposable
{
    public int TileCount { get; }
    public long ByteCount { get; }                      // タイルと目次の合計
    public bool TryGetTile(ulong code, int level, out DensityTile tile);   // そのセルがタイルを持てば真
}

internal readonly ref struct DensityTile
{
    public int BytesPerBin { get; }                     // 1・2・4・8
    public ulong Largest { get; }                       // 行 R3b1。いちばん大きいビンの点の数（タイルの水準のまま）
    public ReadOnlySpan<byte> Bins { get; }             // 256 × 256 のビン（行優先、y × 256 + x）
    public ReadOnlySpan<ulong> Blocks { get; }          // Issue #572。16 × 16 ビンのブロックごとの最大（16 × 16 個、行優先）
    public ulong this[int x, int y] { get; }            // 1 つのビンの点の数
    public ulong LargestIn(int left, int right, int bottom, int top);   // Issue #572。その範囲にかかるブロックの最大
}
```

- **タイルを持つセル**: 表の分けたセル（`Inner`）のうち、点の数が `DensitySplit`（既定 2^18 = 262,144）を超え、水準が 24 以下のものである。水準 L のセルのタイルは、そのセルを 256 × 256 に分けたビン（水準 L + 8 のセル）の点の数を持つ。水準 24 のタイルのビンが格子の 1 目である。`DensitySplit` は、`RawThreshold`（1e7）を基準の画面（約 2048 × 1152）に並ぶタイルの数（8 × 4.5 = 36）で割った約 277,778 を 2 の冪に丸めた値である。行 C3b の計測で 2^18 のままにした（1e9 点で、表との合計が一様 1.33 %、塊 2.80 %。2^17 は 4.68 % と 4.59 %。`docs/adr/0002-density-tiles.md`）
- **ビンの値**: 表が水準 L + 8 まで分かれているところは、表のセルの点の数がビンの値である。表がそれより浅い葉で止まっているところは、葉の点を写しから読み、値から符号を作り直してビンに数える。密度タイルは表と写しから作るので、有限でない点は入らない
- **親と子**: タイルは深い水準から作る。子がタイルを持つ象限（128 × 128 のビン）は、子のタイルの 2 × 2 の和で作る。子がタイルを持たない象限は、上の「ビンの値」で作る
- **仕事の単位**: 1 つのタイルの 1 つの象限が 1 つの仕事である。子がタイルを持つ象限と、同じ位置の点の葉だけの象限は、点の数によらず 1 つの仕事である（前者は子のタイルを足し、後者は 1 点だけを読んで点の数をそのビンに足す）。そのほかの象限は、写しの位置の順に `RowsPerUnit` 点ずつの仕事に分ける（点が `RowsPerUnit` 以下なら 1 つ）。点のない象限は仕事を持たない。分けた仕事は、表を降りて自分の位置の範囲にかかる葉だけを読む。水準が L + 8 以上のセルは 1 つのビンに入るので、写しを読まずに、範囲にかかる点の数を表から足す。写しを読む仕事は、`RowsPerUnit` 点を読むたびに構築が止まったかを確かめる（上の「寿命」）
- **水準とグループ**: 密度タイルの段は、確定の公開の後、タイルを持つセルを選ぶ 1 つの仕事（`PlanDensity`）で始まる。そこから、いちばん深い水準から水準 0 まで、1 水準ずつ進める。1 つの水準は、その水準のタイルの仕事（`Density`）と、次の水準を始める 1 つの仕事（`EndDensityLevel`）である。最後に 1 つの仕事（`PublishDensity`）がタイルを公開する。水準ごとに、その水準のタイルを符号の順に 8 つのグループに分ける（グループ i は ⌊i × T / 8⌋ 番目から。T はその水準のタイルの数）。1 つのタイルの仕事はすべて同じグループに入り、グループは 1 度に 1 つのワーカーが順に進める。グループごとに 65,536 × 8 B = 524,288 B の作業用のタイルを持ち、タイルの最後の仕事が、いちばん大きいビンから幅を決めて詰める。親の水準は子の水準の後なので、子のタイルはいつも詰め終わっている
- **構築が借りるスナップショット**: 密度タイルの段は、公開した確定のスナップショットの表と写しを読む。構築は、公開の直後にそのスナップショットの参照を 1 つ足し、構築が片づくときに返す。`Dispose` が索引の参照を返しても、仕事が読んでいる間は表と写しが残る
- **カウンタの幅**（決定 12・16）: タイルごとに、いちばん大きいビンの値で決める。255 以下は `byte`、65,535 以下は `ushort`、4,294,967,295 以下は `uint`、それを超えれば `ulong` で、飽和しない
- **ブロックの最大**（Issue #572 の 2026-11-30 の決定）: タイルは、ビンの後に、16 × 16 ビンのブロック（16 × 16 個）ごとのいちばん大きいビンの点の数を、`ulong` で持つ（タイル 1 枚に 2,048 B、ビンの 65,536〜524,288 B の 0.4〜3.1 %）。タイルの最後の仕事が、詰める前の作業用のタイルから求める。§5.5.2 の「最大のビン」と「濃さの上端 m」が、画面にかかるブロックの最大を読むためである。ブロックの最大は見積もりにも足す（下の「上限」）
- **上限**: 表と密度タイルの合計を、元データのバイト数の 10 % 以下にする（要件 P-8）。10 % は構築の定数 `TotalShare` で、試験は大きな値を渡す（タイルは 1 つ 65,536 B 以上で、数千点の試験のデータの 10 % に収まらない）。タイルを作る前に、タイルごとの大きさを表から見積もる（ビンと 32 B の目次の行と 2,048 B のブロックの最大）。ビンの値の上限は、表が水準 L + 8 まで分かれていればそのセルの点の数、浅い葉で止まっていればその葉の点の数で、タイルの中のいちばん大きい上限から幅を決める。水準 0 から順に、その水準のタイルの見積もりの合計を足し、10 % から表の大きさを引いた残りを超える水準の手前で止める（決定 12）。実際の幅は見積もりの幅以下なので、実際の合計も上限を超えない。逆に、見積もりの幅は実際より広いことがあるので、実際の幅なら収まる水準を止めることがある。止めた水準があれば、実際の幅なら収まったかを行 C3b の計測で記録する（§9）。止めた水準より深いセルはタイルを持たない
- **公開**: すべてのタイルができてから、目次（符号・水準・幅・いちばん大きいビンの点の数・位置の 32 バイトの行を、水準と符号の順に並べたもの。いちばん大きいビンは行 R3b1 で足した、§5.5.2 の「行 R3b1 の密度と切り替え」）と一緒に確定のスナップショットに 1 度だけ付け、`Version` を増やす。タイルを持つセルが 1 つもない索引（点の数が `DensitySplit` 以下の索引、点のない索引）にも、`TileCount` が 0 の `DensityTiles` を付けて `Version` を増やす。`Tiles` が null でなければ、密度タイルの段は終わっている。タイルは `NativeMemory.AlignedAlloc` のブロックに置き、スナップショットと一緒に解放する。`TryGetTile` は目次を二分探索し（O(log タイルの数)）、確保しない。そのセルがタイルを持たなければ偽を返し、`level` が 0 より小さいか 32 より大きいと `ArgumentOutOfRangeException` である
- **一様な 1e9 点**: 水準 L のセルの点は 1e9 / 4^L で、水準 5 は約 976,563（`DensitySplit` を超える）、水準 6 は約 244,141（超えない）なので、タイルを持つのは水準 0〜5 の 1 + 4 + 16 + 64 + 256 + 1,024 = 1,365 個である。ビンの平均は、水準 0〜3 のタイルで約 15,259・3,815・954・238、水準 4・5 で約 60・15 である。水準 3 のタイルは、平均が 238 でも、65,536 個のビンのいちばん大きい値が 255 を超えるので `ushort` になる。水準 0〜3 の 85 個が `ushort`、水準 4・5 の 1,280 個が `byte` で、85 × 131,072 B + 1,280 × 65,536 B = 95,027,200 B（元データ 8 GB の 1.19 %）になる。ブロックの最大（Issue #572）の 1,365 × 2,048 B = 2,795,520 B を足すと 97,822,720 B（1.22 %）である。見積もりでは、水準 4・5 のタイルも、表の葉（水準 9、約 3,815 点）の点の数がビンの値の上限になるので `ushort` になり、1,365 × 131,072 B = 178,913,280 B（2.24 %）、ブロックの最大を足して 181,708,800 B（2.27 %）である
- **一様なデータのいちばん大きい割合**: いちばん深いタイルのセルが `DensitySplit` をわずかに超えるときである。そのタイルのビンは平均 4 点で 65,536 B / 262,144 点 = 0.25 B / 点、1 つ上の水準はタイルの数が 1/4 で 0.0625、2 つ上は 0.0156 になる。3 つ上からはビンの平均が 256 以上で `ushort` になり、0.0078・0.0020・0.0005・0.0001 と続き、7 つ上からは `uint` で、残りは 0.0001 より小さい。合計は約 0.339 B / 点で、`float` の x, y（8 B / 点）の約 4.2 % である。見積もりでは、表の葉（約 1,024 点）の点の数がビンの値の上限になるので、いちばん深いタイルも `ushort` になる。そこから 6 つ上までが `ushort`（上限は 1,024 点から 16,384 点）、7 つ上から（上限は 65,536 点以上）が `uint` で、合計は 0.5 × 4/3 ≈ 0.667 B / 点（約 8.3 %）である。表（多くても n / 768 行で約 0.52 %）を足しても約 8.9 % なので、一様なデータは見積もりでも上限に届かない。すべてを `uint` で持つと 4 × 0.25 × 4/3 ≈ 1.33 B / 点（16.7 %）になり、10 % を超える
- 塊のあるデータの割合は、行 C3b が測った。外れ値のある塊の 1e9 点で、タイルは水準 0〜24 の 2,354 個、201,514,160 B（2.52 %）、表との合計は 2.80 %、見積もりでも 4.37 % で、上限に届かなかった（`docs/benchmarks/c3b-density-tiles.md`）。ブロックの最大（Issue #572）は 2,354 × 2,048 B = 4,820,992 B（0.06 %）を足す。一様なデータのいちばん大きい割合（上）には、いちばん深いタイルで 2,048 B / 262,144 点 = 0.0078 B / 点、全部の水準で約 0.0104 B / 点（0.13 %）を足す

**定数**。値を決めた行を右に書く。

| 名前 | 値 | 意味 | 決める行 |
| --- | --- | --- | --- |
| `LeafCapacity` | 4096 | 葉の点の数の上限（同じ位置の点の葉と上限で止まった葉を除く）。ヒットテストが 1 つの葉で調べる点の数の上限 | C3a |
| `RowsPerUnit` | 16,384 | 走査の 1 つの仕事が読む行の数。2^20 以下の 2 の冪 | C3a |
| `StopCheckRows` | 256 | 書き込みの単位が、構築が止まったかを確かめる間隔の行の数 | C3a |
| `ReservePiece` | 1 MB | `fallocate` のないファイルシステムで、`posix_fallocate` が 1 回に確保する大きさ | C3a |
| `GroupCount` | 8 | 単位のグループの数。1 つの索引を同時に進めるワーカーの数の上限 | C3a |
| `TableShare` | 0.02 | 表の大きさの上限の、元データのバイト数に対する割合 | C3a |
| `TotalShare` | 0.10 | 表と密度タイルの合計の上限の、元データのバイト数に対する割合（要件 P-8） | C3b |
| 1 回目の数え上げの水準 | 8 | 粗いスナップショットの点の数の細かさ（256 × 256） | C3a |
| 1 回の走査で降りる水準 | 最大 4 | 分けるセル 1 つのカウンタの数の上限（256） | C3a |
| `DensitySplit` | 2^18 | セルがタイルを持つ点の数 | C3b |
| タイルの大きさ | 256 × 256 | 1 つのタイルのビンの数 | C3b |

**行 R3a で決めたこと**（Issue #431）。索引の持ち主と、どの散布が索引を作るか（§5.5.2 の「索引の持ち主」）。GPU へ送る点の読み出し（`ReadBlock`。セルの中の整数の位置）と、位置の基準になる常駐のセルの表（§5.5.2 の「常駐のセルとページ」）。軸の定義域は索引の範囲として渡さない: 索引は列の値から自分で範囲を求めるので、ズームとパンで作り直さない。型は公開しない（決定 1）。

**行 R3a より後で決めること**（Issue #401）。行 R3b1（Issue #462 で決めた。§5.5.2 の「行 R3b1 の密度と切り替え」）: 上限で止まったセルと、タイルを持たない疎なセルの描き方。色の写像（eq_hist は入れない）。切り替えの判定に使う点の数（上限の `Inside + Touching`）。行 R3c（Issue #471 で決めた）: 範囲を索引が求めた軸で、`Count` と `GetCells` が矩形を範囲で切ること（上の「範囲で切る」）。`SeriesHit` に密度の領域の点の数を入れる形（`SeriesHit.Count`、§6.3）。選択部分の密度は、ワーカーが作らず、密度タイルを述語の領域で切り抜いて描く（§6.4）。半径のヒットテストの探し方（`GetCells` に渡す `maxLevel` を画素の大きさで止めるかを含む）は、最良優先の探しにした（§6.3、Issue #471 の決定 19、Issue #496 の計測）。前の形（`maxLevel` 32 で半径にかかる葉をすべて引き、葉ごとに先頭の `LeafCapacity` 点まで読む）の仕事は、半径にかかる葉の数 × `LeafCapacity` 点に比例する。行 C3a の計測では、塊の中心の半径 8 画素に中央値 7,378〜54,241 個、最大 145,497 個の葉がかかった。その場面は最初の 1,024 の葉しか読んでおらず、p99 の 10〜19 ms は、その 1,024 の葉を読んだ時間である（全部の葉を読む時間はこれより長い。Issue #473、`docs/benchmarks/c3a-spatial-index.md`）。行 R3d1〜R3d3（Issue #499 で決めた。§5.5.2）: カテゴリごとの密度の順によらない合成（行 R3d1）。エンコードの列を元の位置で Morton 順に並べ直した派生データ（決定 10、行 R3d2）。1 つの層をパネルごとの 1 つの索引で描くことと、索引の保管庫（行 R3d3）。カテゴリごとの密度の持ち方、並べ直す時期、256 パネルの構築の時間は、試作（Issue #517）の後に決める。

**要素の索引**（行 R3e3、Issue #504 の決定 12・15・19・26、Issue #834）。要素が 131,072 を超える rect・segment・bar の層は、点の索引と別の索引を持つ。要素は広がりを持つので、中心だけを見る点の索引では、画面にかかる要素を数えられない。索引が答えるのは、画面にかかる要素の数の上限、正確な数、それらの要素がある写しの範囲である。層からの使い方は §5.5.3 の「行 R3e3 の大きなデータの道」にある。型はすべて internal である。

```csharp
public sealed class PlotWorkerPool
{
    internal ElementIndex BuildElementIndex(in ElementIndexInput input);
}

internal readonly record struct ElementIndexInput
{
    public required ElementKind Kind { get; init; }     // Rect か Segment
    public required ElementEdge X0 { get; init; }       // 列の値 + 定数、または 1 つの値。Y0・X1・Y1 も同じ
    public Column? Values { get; init; }                // 色の値の列。写しに一緒に並べる
    public required RowRange Rows { get; init; }
    public IScale? XTransform { get; init; }            // YTransform も同じ
    public string? TempFolder { get; init; }
}

internal sealed class ElementSnapshot
{
    public long ElementCount { get; }
    public long ExcludedCount { get; }                  // 端のどれかが有限でない行の数
    public ScaleRange XRange { get; }                   // YRange も同じ
    public ElementCount CountAtMost(in SpatialRect view, double pixelWidth, double pixelHeight, long limit, Span<ElementRange> ranges);
    public ElementCount CountExact(in SpatialRect view, long limit, Span<ElementRange> ranges);
    public void ReadElements(long first, Span<double> x0, Span<double> y0, Span<double> x1, Span<double> y1);
    public void ReadRows(long first, Span<long> rows);
    public void ReadValues(long first, Span<double> values);
}
```

- **状態・公開・参照の数・失敗・破棄**: 点の索引と同じである（上の「状態と公開」）。`WorkerIndex`・`IndexBuild`・`IndexSnapshot` が両方の共通の部分を持つ。要素の索引は、途中のスナップショットを公開しない。最初の構築が終わるまでのスナップショットは何も持たず、`IsFull` が偽で、問い合わせると `InvalidOperationException` を投げる
- **入力**: 要素の端は、列の値に定数を足したものか、1 つの値である。定数は変換の前に足す。数の x の bar は、x の列 ± 幅の半分と、基準の値と、y の列になる。rule は、パネルの端から端まで伸びる軸の端を 1 つの値にし、問い合わせの矩形のその軸を ±∞ にする。rect の 2 つの角はどちらが先でもよい。端のどれかが（変換の後に）有限でない行は索引に入れない
- **鍵**（決定 12、試作の hyb1）: 各軸の範囲を [0, 1] に写し、要素の中心を 2^28 × 2^28 の格子の Morton 符号にする。要素の大きさから、軸ごとに水準 L（2^−L ≥ 大きさとなる最も深い L、0〜26）を決め、2 水準ずつまとめた 14 × 14 のグループに分ける。鍵は、上の 8 ビットがグループ、下の 56 ビットが中心の符号である。大きさの近い要素だけが同じ四分木に入るので、縦に長い bar も、1 軸だけの拡大も、画面の周りの少しのセルで数えられる
- **表**: グループごとの四分木で、1 セルに 48 バイトの行を持つ。セルは、要素の中心をすべて含む最も小さいセルに詰める。葉は 256 要素以下か、鍵がすべて同じ要素である。行には、写しの中の範囲、子の位置、要素の外接箱を入れる。外接箱は範囲に対する比の `float` で、外側に丸める
- **写し**（決定 15）: 鍵の順に並べた要素の端を、列の型のまま持つ。同じ列を使う端は 1 つの領域を共有する（bar の左右の端）。定数と、変換のない `UniformColumn` は持たず、行の番号から計算する。変換のある端は、変換した値を持つ（`float` の列は `float`、ほかは `double`）。最後の領域は元の行の番号である。置き場所の規則は点の写しと同じで、列のどれかがメモリマップなら一時ファイルに置く。葉の中の要素は、葉が 1 つのバケツに収まるときは行の順に並ぶ（既定の調整ではいつも収まる。複数のバケツにまたがる葉では並ばないので、行の順が要る側は `ReadRows` で並べ直す）が、写しの全体は行の順ではない。要素を行の順に重ねて描く側は、`ReadRows` で並べ直す
- **構築の段**: 範囲（チャンクの統計を使う）→ 区切り → 数え上げ → 書き込み → バケツの中の並べ替え → 表。区切りでは、行の標本の鍵から四分木のセルをバケツに切る。1 バケツは 32,768 要素を目安にし、最大 60,000 個にする。数え上げは各行のバケツの番号を 1 行 2 バイトの一時の配列に書き、書き込みは番号のとおりに置く。途中で列が変わっても、書く場所は数えた数を超えない。バケツは互いに独立なので、並べ替えは空いたワーカーが 1 つずつ取る。並べ替えは、葉になるまで 4 つの子に分けることを繰り返し、同じ子の要素は行の順のままにする。標本の取り方は行の数だけで決まるので、表と写しはワーカーの数によらず同じバイトになる。表のセルは、バケツの切り方にもよらない
- **上限を数える**（`CountAtMost`）: グループの根から、画面の外のセルを捨て、外接箱が画面の中にあるセルは中を見ずに全部数える。画面の端にかかるセルは子に降りる。次のセルは降りずに全部数える: 葉、外接箱がどちらの軸でも 1 画素以下のセル、そして、要素の中心がすべて、画面をグループの大きさの半分だけ広げた範囲にあるセル（loose の規則）。要素は読まない。仕事は画面の周の長さに比例する
- **正確に数える**（`CountExact`、決定 26）: 画面の端にかかる葉では、要素を 1 つずつ調べる。画面と要素は、どちらも縁を含み、1 点でも共有すれば数える。segment は、外接箱が画面にかかり、画面の角が線の両側に分かれるときに当たる。先に画面の中にあるセルだけを数え、`limit` を超えたら要素を読まずに終える。超えないときだけ葉の要素を調べる。1 回の仕事は、端にかかる葉の要素の数に比例する。メモリマップの列の索引では、写しのページの読み込みを待つことがある
- **範囲を集める**: 両方の問い合わせは、数えた要素のある範囲を、写しの順に `ranges` に書く。続いた範囲は 1 つにまとめる。`Inside` が真の範囲の要素はすべて画面にかかり、偽の範囲は、描く側が要素ごとに調べる。`ranges` が足りないときも、要る数を `Ranges` に返す。`limit` を超えて止まったときは、`IsOverLimit` が真で、範囲は途中までである
- **確保と速さ**: 問い合わせは確保しない。構築は決定 19 の目標（1e8 要素で元の列 1 GB/s）に届いておらず、測った値は `docs/benchmarks/r3e3-element-index.md` にある。正確な数え上げは、1 軸だけを拡大した 1e8 の segment で約 30 ms かかる。そのため、フレームは上限の数で判断し、正確な数はワーカーで数え、出たら絵を差し替える（Issue #504 の決定 31）。構築の速さは、測った値のままにする（同じく決定 30。作り終えるまでは暫定の絵を出す）

### 3.5 ストリーミング

追記は表の単位で行う（Issue #835 の決定 2）。利用者は `AppendableTable` を作り、その `Table` を描く。1 回の追記は、保存した列の全部に同じ行数を書き、`Commit` で行数を 1 つだけ公開する。フレームは、始まりに読んだ行数までを、どの層でも同じに描く。

```csharp
public sealed class AppendableTable : IDisposable
{
    public static AppendableTableBuilder Create();
    public DataTable Table { get; }                    // 描く表。プロットを作るときと、列の参照を作るときに使う
    public long Length { get; }                        // 公開した行数。どのスレッドから読んでもよい
    public AppendBatch BeginAppend(int rowCount);      // 開いている追記があれば InvalidOperationException
    public void Dispose();                             // 描いたレンダラとエンジンを Dispose した後に呼ぶ
}
public sealed class AppendableTableBuilder
{
    public AppendableTableBuilder Add<T>(string name) where T : unmanaged, INumber<T>;   // 値を書く列
    public AppendableTableBuilder AddUniform(string name, double start, double step);    // 行数と一緒に伸びる
    public AppendableTableBuilder AddUniformInteger(string name, long start, long step);
    public AppendableTable Build();
}
public readonly ref struct AppendBatch
{
    public long FirstRow { get; }
    public int RowCount { get; }
    public void Write<T>(ColumnRef<T> column, ReadOnlySpan<T> values) where T : unmanaged, INumber<T>;
    public void Commit();
    public void Dispose();                             // Commit していなければ、表は追記の前のまま
}
```

- **書き手**: 追記はどのスレッドからでもよいが、同時に開けるのは 1 つだけである（決定 3）。2 つ目の `BeginAppend` は、待たずに `InvalidOperationException` を投げる。書き手は描画を待たず、描画も書き手を待たない
- **1 回の追記の検査**: 値の数が `RowCount` と違う `Write` は `ArgumentException`、同じ列への 2 度目の `Write` と、書いていない列を残した `Commit` は `InvalidOperationException` で、どれも表を変えない。書いていない列を足してから `Commit` し直してよい。`Commit` しないで `Dispose` した追記の値は、公開した行数より先に残るだけで、だれも読まず、次の追記が上書きする
- **置き場**: 列ごとに、値をチャンク（2^20 行、§3.2）ごとの別のネイティブメモリに置く。LOD のバケットと和（§3.3）も、チャンクごとの別のブロックに置く。チャンクのメモリは、そのチャンクの最初の行で全部を確保する（`float` の列は、1 チャンク 4,194,304 B（4.0 MiB）と、その LOD）。チャンクどうしは独立しているので、古いチャンクだけを捨てられる（リングバッファ、行 C4c）
- **集計**: 追記したスレッドが、足した行だけの統計と LOD を計算し、その後で行数を公開する（決定 9）。バケットは、中の行が全部そろったときに 1 度だけ書き、上の水準のバケットもそのときに作る。まだ行のそろわないバケットは書かない
- **末尾の読み方**: 読み手は、自分の行数より下で終わるバケットだけを使い、残りの行（最も細かい水準で 64 行未満）は生の値を読む。行の足りないバケットを読むことがないので、末尾の絵は暫定ではない（不変条件 4）
- **ほかの表には入れない**: 追記できる表の列を `DataTableBuilder.Add` に渡すと、`ArgumentException` を投げる。受け取ると、表の長さは作ったときのままで列だけが伸び、フレームの行数にも揃わない
- **版**: 追記できる列の `Version` は、追記と `Invalidate` で増える。公開した行の値は変わらないので、`Invalidate` は版を増やすだけで、統計と LOD を作り直さない

**順序の決まり**: 読み手がロックを取らずに読めるのは、次の順で書き、逆の順で読むからである。

1. 書き手は、値、バケットと和、埋まったチャンクの統計の順に書く。どれも、その時点で公開した行数の読み手が使わない場所である
2. 新しいチャンクが要るときは、ブロックの配列を写して伸ばし、`Volatile.Write` で差し替える。前の配列はそのまま残るので、持っている読み手は読み続けられる。写すのはブロックの番地だけで、値は写さない
3. 最後に行数を `Volatile.Write` で書く（公開）
4. 読み手は、先に行数を `Volatile.Read` で 1 度だけ読み、その後で配列、統計、バケット、値を読む。読んだ行数より下のものは、全部見える
5. 書き手の入れ替わりは `Interlocked.CompareExchange` で守る。次の書き手は、前の書き手が書いたものを全部見る

チャンクの統計は、チャンクが埋まったときに 1 度だけ書く。途中まで埋まったチャンクの最小と最大は、バケットと 64 行未満の生の値から、和と値の数は、4,096 行ごとの和（§3.3）と 4,096 行未満の生の値から、読むときに求める。単調非減少かどうかは、順序を初めて崩した行の番号を 1 つ持ち、読み手が自分の行数と比べる。

**ピン**: 計画は、利用者の表そのものでなく、行数を自分で持つ写し（ピン）を描く。ピンは同じ列のメモリを指し、行数だけが別である。フレームの途中で行が増えても、層とワーカーは同じ行数を見る。ピンの進め方は §4.8 の「伸びる表」にある。

**解放**: `Dispose` は列のメモリをその場で放す。描いているエンジンとレンダラを先に `Dispose` する。計画が捨てたワーカーの仕事は待たないので、先に放すと、仕事が解放済みのメモリを読みうる。ネイティブメモリの列（§3.2）と同じ約束である。

**遅れ**: 2 フレーム以内（要件 P-7）は、line・step・area の層だけに当てる（決定 4）。131,072 行を超える point の層と、要素の索引を持つ層（§5.5.3 の「行 R3e3 の大きなデータの道」）は索引を作り直し、全行を計算し直す層（Stat、数の x の積み上げ）は計算をやり直す。その間は前の絵を暫定として描く。空間タイル索引への追記は v1 で作らない（要件 §7、Issue #401 の決定 6）。

**まだないもの**: リングバッファは行 C4c、カテゴリの列の追記は行 C5 で作る。リングバッファは、固定の数のチャンクに 1 つ分を足して使い回す。行の番号は最初の行から数え続ける `long` で、使い回さず、捨てたチャンクの統計と LOD もまとめて捨てる（決定 15・16）。

### 3.6 座標の精度

日時のティック（`long`）や遠い原点を持つ倍精度の値を float32 で GPU に送ると、深くズームしたときに点の位置が画素の単位で揃ってしまう（POC で起きた問題、要件 R-6）。

CPU の `double` でも同じことが起きる。2026 年の .NET のティック（約 6.39e17）の `double` の 1 ulp は 128 ティック（12.8 µs）、Unix 起点の ns（約 1.79e18）では 256 ns で、幅 1,920 画素なら .NET のティックで表示範囲が約 24.6 ms（1,920 × 128 ティック）より狭いと、画素列の境界が増加しなくなる（PR #10 のレビュー、Issue #11）。

- **原点と差**（行 D2、Issue #11）: スケールの空間（§4.2）の値は、CPU では `long` の原点と、原点からの `double` の差の組で扱う。軸ごとに原点を 1 つ持ち、ビュー範囲（§6.2）・M4 の境界と出力（§5.5.1）・画素への写像は、すべて差で計算する。差は小さく保たれるので、`double` の 53 ビットはビューの中の位置の細かさに使われる
- **原点の選び方**: 原点は整数（列の単位）で、範囲の下端の整数部 ⌊下端⌋ とする。`long` に入らなければ `long` の範囲に収めた値にする。ビュー範囲が変わるたびに、原点 += ⌊下端の差⌋、差 −= ⌊下端の差⌋ と付け直すので、下端の差は [0, 1) にある（原点を `long` の範囲に収めたときを除く。下の「原点が `long` に収まらないとき」）。付け直しの丸めの上限は次のとおりで、どれも画素の位置では無視できる（PR #86 のレビュー）。パンを続けても差は大きくならない
  - 下端の差 d: d ≥ 0 なら d − ⌊d⌋ は正確である。d ∈ [−1, −0.5] と d < −1 でも、結果の [0, 1) の刻みは d の刻み以下なので正確である。d ∈ (−0.5, 0) では d + 1 ∈ (0.5, 1) の刻み 2^−53 に乗らないことがあり、結果の 1 ulp の半分（2^−54）以下だけ丸まる（例: −0.3 + 1 は 5.6e-17 丸まる）
  - 上端の差 u: 原点が上がる（⌊下端の差⌋ ≥ 0）ときは、u が 2^53 未満なら正確である。原点が下がるときは u に整数を足すので、結果の刻みが粗くなり、結果の 1 ulp の半分以下だけ丸まる（例: 0.5 + 2^−53 に 1 を足すと丸まる。行 D2 の実装で見つけた）。u が 2^53 以上（データの幅が 2^53 単位を超える全体の表示）でも、結果の 1 ulp の半分以下だけ丸まる
  - 画素では、表示範囲の幅を s として、下端は (W / s) × 2^−54 以下、上端は W × ulp(u) / (2s) 以下で、u ≤ 1 + s なので s が 1 単位以上なら W × 2^−53 ほどである。s が 1 単位以上なら、幅 1,920 で約 1e-13 画素以下。s が §4.8 の狭い domain の限界（約 W × 2^−53）に近いと下端の分は半画素ほどになるが、それより狭い domain は境界が増加せず描かない
  - **原点が `long` に収まらないとき**（Issue #403）: ⌊下端⌋ が `long` の外（下端が約 −9.22e18 より小さいか、約 9.22e18 以上）なら、原点は `long.MinValue` か `long.MaxValue` に収め、下端の差は [0, 1) を外れて、下端から原点を引いた `double`（1 回丸める）になる。たとえば `double` の列の [−8e307, 8e307] は、原点 `long.MinValue`、下端の差 −8e307、上端の差 8e307 になる。下端が `long` の外にある間、付け直しは原点を同じ端に収めたままで、差を変えない（上の丸めは起きない）。差は値と同じ大きさなので、位置の細かさは原点 0 の `double` と同じ（値の ulp）になり、§4.8 の境界の検査（W + 1 個の境界が狭義に増加する）と §6.2 のズームの限界が、画素を区別できない範囲を描かせない。§4.8 の「範囲の幅」の不変条件の下でも、この場合は起きる（[1e300, 2e300] の domain、上の [−8e307, 8e307]）。不変条件で起きなくなるのは、上端の差 − 下端の差 が `double` で ∞ になる範囲（−`double.MaxValue` から `double.MaxValue` など）だけである。`long` の列と整数の `UniformColumn` は原点が列の値なので、この場合にならない。2 つの原点の差（アニメーションの補間、二次の追従、スナップショットの原点）は `Int128` で正確に引いて 1 回丸める。`long` で引くと、両端に収めた 2 つの原点の差 2^64 − 1 があふれる
  - 付け直しは internal の値の型 `ScaleRange`（原点・下端の差・上端の差）の 1 つの関数で行い、コンパイルの domain（§4.8）と行 I1 のビュー（§6.2）が同じ関数を使う
  - 原点を domain の始まりに固定すると、データの幅が 2^53 単位（.NET のティックで約 28.5 年）を超えたとき、終わりのほうで差がまた丸まる。ビューごとに付け直せば、差は常に小さい
- **差の計算** d(v): 列の値 v から原点 o を引いた `double`。列の型ごとに次のとおりで、どれも v について単調非減少である
  - `long` の列と整数の `UniformColumn`: `(double)((Int128)v − o)`。正確な差を 1 回だけ丸める。`Int128` で引くので、`long` の差があふれる値（`long.MaxValue − long.MinValue`）でも正しい。差が 2^53 未満なら誤りがない
  - `int`・`byte` の列: `long` と同じ式（`long` にして引く）
  - `float`・`double` の列と、`double` の `UniformColumn`: `(double)v − (double)o`。v 自身の精度より細かくはならないが、原点の近くの値の差は正確である（Sterbenz の補題: y/2 ≤ x ≤ 2y なら x − y は丸めなしで表せる）。o が 2^53 を超えると `(double)o` 自体が ulp(o)/2 以下だけ丸まり（2026 年のティックで最大 64）、その列のすべての点が境界（原点からの正確な差）に対して同じ量だけずれる。ずれは原点の近くの v の 1 ulp の半分以下で、列自身の分解能の中にある。総当たりのテストも同じ式の値で判定する（PR #86 のレビュー）
  - 原点 0 では、`double` の値は今の値と同じになる。0〜1 のような普通のデータでは原点は 0 か −1 で、原点 −1 でも画素の位置は丸めの最後のビットほどしか変わらない
- GPU には「原点からの差」を float32 で送る。原点はチャンク（またはタイル）ごとに CPU が `long` で持ち、フレームごとに「チャンクの原点 − ビューの原点」を `Int128` で正確に引いて `double` にし、ビューの下端の差を引いた値を定数として渡す
  - 散布の常駐の点（行 R3a）は別の形である。セルの中の位置を 32 ビットの整数で送り、頂点シェーダが、画面の中の基準の位置との差を整数のまま引いてから画素にする（§5.5.2）。`float32` の差は、原点からの広がりの 2^-24 までしか表せず、x と y の拡大の度合いが違う画面を守れない（PR #432 のレビュー）
  - 3D の点も同じ理由で、八分木の節点の基準からの 32 ビットの整数を x・y・z で送り、節点ごとの基準と倍率を CPU が倍精度で持つ。3D のズームも軸ごとの範囲を変えるので、カメラの原点からの `float32` の差は使わない（§13.2、Issue #470 の決定 12）
- M4 の経路（§5.5.1）では、CPU が原点からの差から画素の座標まで倍精度で計算してから頂点を作るので、float32 の問題は起きない

### 3.7 ラスタ（行 G9）

ラスタは、行優先の 2 次元の格子である（Issue #196）。中身は §3.1 の `Column<T>` で持ち、管理・ネイティブ・メモリマップの 3 つの置き方と、写さずに包む口（要件 D-3）と `Invalidate` をそのまま使う。

```csharp
public abstract class Raster                            // 行 G9。行優先の 2 次元の格子（Issue #196）
{
    public int Width { get; }
    public int Height { get; }
    public bool IsRgba { get; }                         // Rgba で作ったラスタ（1 画素 4 バイト）
    public Column Values { get; }                       // 包んだ列
    public void Invalidate(int firstRow, int rowCount); // 書き換えた行。Values.Invalidate へ渡す
    public static Raster<T> Of<T>(Column<T> values, int width) where T : unmanaged, INumber<T>;   // 数のラスタ
    public static Raster<byte> Rgba(Column<byte> values, int width);                                // RGBA の画像
}

public sealed class Raster<T> : Raster where T : unmanaged, INumber<T>
{
    public new Column<T> Values { get; }
}
```

- **大きさ**: 幅と高さは 1 以上の `int`。数のラスタは列の長さが幅 × 高さ、RGBA は 4 × 幅 × 高さで、割り切れなければ、または高さが `int` に入らなければ、長さと幅を書いた `ArgumentException`。`values` が null なら `ArgumentNullException`、幅が 1 未満なら `ArgumentOutOfRangeException`。要素の総数は `long` で、1 辺が D3D11 のテクスチャの上限（16,384）を超えるラスタも、下のタイルに分けて描く
- **値**: 数のラスタは §3.1 の 5 つの値の型（`float`・`double`・`int`・`long`・`byte`）。`float`・`double` の NaN は欠けで、描かない（透明）。RGBA は 1 画素 4 バイト（R・G・B・A）で、アルファは前乗算しない値（`Color` と同じ）。GPU へ送るときに前乗算する
- **書き換え**: `Invalidate(firstRow, rowCount)` は、その行の要素の範囲を `Values.Invalidate` へ渡す。行が範囲の外なら `ArgumentOutOfRangeException`。列の `Invalidate` を直接呼んでもよい（下のミップマップはチャンクの世代で書き換えた行を知る）
- **持ち主**: ラスタは列を包むだけで、`IDisposable` ではない。列の寿命は利用者が持つ（`DataTable` と同じ、§3.1）
- **タイルとミップマップ**（`RasterPyramid`、internal）: 段 0 は元のラスタそのもので、写さない。段 ℓ（ℓ ≥ 1）は、段 ℓ − 1 の 2 × 2 の画素の平均で、幅と高さは ⌈前の段 / 2⌉（端の 1 画素はそのまま）。最上の段は幅と高さがどちらも 256 以下になる段である。どの段も 256 × 256 のタイルに分け、GPU へはタイルの単位で送る（§5.5.3）
  - **平均**: `float`・`double` は NaN を除いた平均で、4 つとも NaN なら NaN。整数の型は平均を最も近い整数に丸める（ちょうど半分は 0 から遠い方。4 つの和はあふれない幅で取り、`long` は 128 ビット）。どの段もラスタと同じ型で持つので、段 1 から上の合計は元の約 1/3（1/4 + 1/16 + … < 1/3）である。RGBA は前乗算した 4 つの値の平均を前乗算のまま持つ（前乗算しない平均は、透明な画素の色を混ぜて縁を暗くする）
  - **メモリ**: 段 1 から上は、ネイティブのメモリ（§3.2 のネイティブのストレージと同じ `NativeMemory.AlignedAlloc`）に持つ。2 万 × 2 万の `float`（1.6 GB）で約 530 MB である。元の約 33 % で、要件 P-8（LOD の索引は元の 10 % 以下）の例外として要件に書く（オーナーの決定、Issue #196）。10 % に収める形（段 1 を持たず元の段から読む）は、2 倍に縮めた表示で 4 倍のデータを送ることになり、1 フレームの転送の予算（§5.5.3）を超える（`design-decisions.md`）。RAM に載らないほど大きいラスタのミップマップをファイルに置く形は、行 G9 では作らない
  - **作る仕事**: ワーカーが、タイルの行ごとに段 1 を作り、続けて上の段を作る（O(N)、要件 N-8）。計画がラスタごとに 1 つ持ち、同じラスタを使う層で共有する（ピラミッドと同じ、§4.8）
  - **作り直し**: 列のチャンクの世代（§3.2）を段ごとに覚え、変わったチャンクにかかる行のタイルと、その上の段の対応するタイルだけを作り直す。どの行が変わったかはチャンクの単位で分かるので、`Invalidate(firstRow, rowCount)` は、その行を含むチャンクの行の分を作り直す
  - **版**: ミップマップは作ったときの列の版を持ち、古い版の段は暫定の表示として描く（不変条件 4）
  - **更新の進め方（行 W1b3、Issue #314）**: 更新は、各段の平均の仕事（`RunChunks`）の Task に次の段の仕事をつなげて進め、待つスレッドを作らない（決定 1）。フレームは、更新が走っているか、最初の更新が終わったかを見るだけで、待たない。ヘッドレスは、つなげた Task の終わりを待つ（決定 6）。塊の 1 つが例外を投げると、まだ始めていない塊は飛ばし、動いている塊が全部戻ってから Task を失敗で終える。待つ側は同じメモリにもう一度書くか、メモリを返すからである（Issue #886）
    - 更新を始めるときに、読むチャンクの世代を取っておき、全部の段の平均が成功してから記す。失敗したら記さない。今の `Update` は平均の前に記すので、失敗したチャンクを二度と作り直さない（決定 4）
    - 平均の仕事の例外は、そのミップマップを読む層の失敗にする（`WorkFailed` を 1 回）。もう一度更新するのは、列の版が動いたときだけで、同じ版では始め直さない（決定 4、PR #311 の教訓）
    - 段は同じネイティブのメモリに上書きする。更新の間は、どの段のタイルも常駐キャッシュへ送らない（§5.5.3。決定 2・3）
    - 行 W1b3 の実装: 更新の仕事は平均だけを行う。読んだ世代を記すことと、帯の印を進めることは、終わった更新をフレームが見つけたときに、計画のスレッドで行う。そのため、帯の印と世代は計画のスレッドだけが触る。更新の間は帯の印が動かないので、置いてあるタイルは同じ記述子で見つかる。置いていないタイルは送らず（`ResidencyCache.Find`）、上の段で埋める
    - 更新の途中でミップマップを捨てるとき（計画の `Dispose`、仕様の変更、層の作り直し）は待たない。段のメモリの解放を、走っている平均の仕事が終わるまで延ばす（決定 5）

## 4. GoG 層

### 4.1 仕様モデル

プロットは不変の値（`record`）の木で宣言する。

| 要素 | 内容 |
| --- | --- |
| `PlotSpec` | データ、レイヤーの並び、スケール、座標系、ファセット、ガイド、テーマ、インタラクション |
| `LayerSpec` | Geom、Stat、Position、エンコーディング（チャネル → 列の参照・定数・スケールの指定）、レイヤー固有のデータと変換 |
| `ScaleSpec` | 種類、domain、range、nice、zero、reverse、clamp、ガイドの書式 |
| `CoordSpec` | cartesian（flip を含む）、polar |
| `FacetSpec` | wrap / grid、行と列の列参照、軸の共有 |
| `FigureSpec` | 複数のプロットの並べ方（concat、grid）。プロットの間のリンクは仕様に書かず、`PlotEngine.Links` で持つ（§6.4、行 I3b） |

- 仕様の各ノードは同一性（`SpecId`）を持つ。仕様を差し替えたら、新旧を比べて何が変わったか（データ・Stat・スケール・配置・見た目）を求め、変わった段だけを計算し直す（要件 G-13）
- Geom・Stat・スケールは公開のインターフェース（`IGeom`・`IStat`・`IScale`）で足せる（要件 N-6）。プロットの種類は随時足していく（要件 G-14）。新しい種類はまず既存の Geom・Stat・Position・座標系の組み合わせで表せるかを確かめ（例: 箱ひげ図は summary の Stat と rect・rule・point の Geom）、表せないときだけ新しい Geom・Stat・座標系を作る。組み込みのものは `sealed` のクラスにする。インターフェースの呼び出しはレイヤーごと・フレームごとに起き、点ごとには起きない

**行 G1 の仕様の型**: G1 は、上の表のうち、データ・線のレイヤー・x と y の位置のスケール（linear）だけを持つ（Issue #76）。ほかのメンバー（座標系・ファセット・ガイド・テーマ・インタラクション、ほかの Geom とスケール）は、それを作る行で足す（`.cursor/rules/scope.mdc`）。後から足しても既存の利用者のコードが壊れないよう、仕様の型は位置引数の record にせず、init のプロパティにする。

```csharp
public readonly record struct SpecId(long Value);       // プロセスで一意。0 は使わない

public abstract record SpecNode                          // 仕様のノードの基底。持つのは Id だけ
{
    public SpecId Id { get; }                           // 作るとき、と `with` で写すたびに新しく振る
    private protected SpecNode();
    protected SpecNode(SpecNode original);              // 写しのコンストラクタ: 中身は派生の record が写し、Id は新しく振る
    // sealed でない record の写しのコンストラクタは protected 以上が要る（CS8878）ので、利用者はこれを通して派生できる。
    // G1 のコンパイルは組み込みの型だけを受け、知らない種類は拒む（§4.8 の検査）
}

public sealed record PlotSpec : SpecNode
{
    public required DataTable Data { get; init; }
    public required IReadOnlyList<LayerSpec> Layers { get; init; }
    public ScaleSpec ScaleX { get; init; }              // 既定は Scale.Linear()（domain は学習）
    public ScaleSpec ScaleY { get; init; }
    public string? Title { get; init; }                 // 行 G3。null か空ならタイトルなし
    public Theme Theme { get; init; }                   // 行 G3。既定は Theme.Light（§4.7）
    public CoordSpec Coord { get; init; }               // 行 G10。既定は Coord.Cartesian()（§4.4）。PlotSpec の中では
                                                        // このプロパティが静的クラス Coord を隠すので、既定値は HyperPlot.Coord で書く
    public ColorScaleSpec? ScaleColor { get; init; }    // 行 G7c。ColorBy と FillBy が共有する色のスケール。null なら列の種類で決める（§4.2）
    public SizeScaleSpec? ScaleSize { get; init; }      // 行 R3f。SizeBy が共有する大きさのスケール。null なら Scale.Size()（§4.2）
    public ShapeScaleSpec? ScaleShape { get; init; }    // 行 R3f。ShapeBy が共有する形のスケール。null なら Scale.Shape()（§4.2）
    public ContinuousScaleSpec? ScaleX2 { get; init; }  // 行 G6a。二次の独立した x のスケール。SecondaryX の層が載る。null ならなし
    public ContinuousScaleSpec? ScaleY2 { get; init; }  // 行 G6a。二次の独立した y のスケール。SecondaryY の層が載る。null ならなし
    public FacetSpec? Facet { get; init; }              // 行 G6b。ファセット（下の「行 G6b のファセット」）。null なら 1 つのパネル
    public string? Subtitle { get; init; }              // 行 I4a。タイトルの下の副題。null か空ならなし（§4.6）
    public string? Caption { get; init; }               // 行 I4a。プロットの右下の注記。null か空ならなし（§4.6）
    public IReadOnlyList<AnnotationSpec> Annotations { get; init; }  // 行 I4a。注釈（下の「行 I4a の注釈」）。既定は空。1,024 個まで
}

// 行 I4a: 注釈（要件 I-5、Issue #382）。データの層の後に、パネルで切り抜いて描く（§5.4）
public enum AnnotationCoord { Data, Data2, Panel }      // 軸ごとの固定: 主のスケールの値、二次のスケールの値、パネルの中の割合（その軸の画面の向きに沿う。下の注）

public readonly record struct AnnotationValue(AnnotationCoord Coord, long Origin, double Offset)  // 値は Origin + Offset（§3.6）
{
    public static AnnotationValue Data(double value);   // 主のスケールの値（原点は §3.6 のとおりに選ぶ）
    public static AnnotationValue Data(long origin, double offset);  // 時間の軸の原点の精度を落とさない形
    public static AnnotationValue Data2(double value);  // 二次のスケールの値
    public static AnnotationValue Panel(double share);  // パネルの中の割合。原点は 0
}

public readonly record struct AnnotationPoint(AnnotationValue X, AnnotationValue Y);
// 点の X はいつも x のスケールの画面の向き（flip では縦）に、Y は y のスケールの向きに沿う。Panel の割合は、その向きのパネルの端からで、
// 横は左が 0、縦は下が 0。スケールの Reverse には依らない。軸ごとに Data と Panel を混ぜても、flip で意味が保たれる（PR #383 のレビュー、
// Issue #382 の決定 18）

public enum MarkerShape { Circle, Square, Cross, Triangle, Diamond, X }   // 行 R3f で Triangle・Diamond・X を足す。Cross は縦と横の線（+）、X は斜めの線（×）。値は 0〜5 で、前の 3 つの値は変えない

public abstract record AnnotationSpec : SpecNode        // 新しく作るコンストラクタは private protected
{
    public int? Panel { get; init; }                    // null ならファセットのすべてのパネル、番号ならそのパネルだけ。描くパネルの外の番号は、そのフレームで描かない（例外にしない）
    public Color? Color { get; init; }                  // null ならテーマの Foreground
    public bool Draggable { get; init; }                // 既定は偽。偽はヒットテストに出ない（§6.3）
}

public sealed record LineAnnotationSpec(AnnotationPoint From, AnnotationPoint To) : AnnotationSpec
{
    public float Width { get; init; } = 1;              // DIP
}

public sealed record RectAnnotationSpec(AnnotationPoint Corner, AnnotationPoint Opposite) : AnnotationSpec
{
    public float Width { get; init; } = 1;              // 縁の太さ、DIP
    public Color? Fill { get; init; }                   // null なら塗らない
}

public sealed record TextAnnotationSpec(AnnotationPoint At, string Text) : AnnotationSpec
{
    public float? Size { get; init; }                   // DIP。null ならテーマの TickLabelSize
    public TextAlign Horizontal { get; init; } = TextAlign.Left;
    public TextBaseline Vertical { get; init; } = TextBaseline.Bottom;
}

public sealed record MarkerAnnotationSpec(AnnotationPoint At) : AnnotationSpec
{
    public MarkerShape Shape { get; init; } = MarkerShape.Circle;
    public float Radius { get; init; } = 4;             // DIP
}

public static class Annotation                          // 作る口。Line(from, to)・Rect(corner, opposite)・Text(at, text)・Marker(at)
{
    public static LineAnnotationSpec Line(AnnotationPoint from, AnnotationPoint to);
    public static RectAnnotationSpec Rect(AnnotationPoint corner, AnnotationPoint opposite);
    public static TextAnnotationSpec Text(AnnotationPoint at, string text);
    public static MarkerAnnotationSpec Marker(AnnotationPoint at);
}

// 行 G6b: ファセット（要件 G-8、Issue #238）。分ける列はカテゴリの列
public enum FacetScales { Fixed, FreeX, FreeY, Free }  // 軸の共有。Fixed は全パネルで 1 つ、Free の向きはパネルごと（ggplot2 の scales）

public abstract record FacetSpec : SpecNode             // 新しく作るコンストラクタは private protected
{
    public FacetScales Scales { get; init; }            // 既定は Fixed
}

public sealed record FacetWrapSpec : FacetSpec          // 1 つの列の値ごとのパネルを、行を折り返して並べる
{
    public required ColumnRef By { get; init; }         // カテゴリの列
    public int? ColumnCount { get; init; }              // 並べる列の数。null なら R の n2mfrow。1 以上
}

public sealed record FacetGridSpec : FacetSpec          // 行の列と列の列の値の組ごとのパネルを、格子に並べる
{
    public ColumnRef? Rows { get; init; }               // 行に分けるカテゴリの列。null なら 1 行
    public ColumnRef? Columns { get; init; }            // 列に分けるカテゴリの列。null なら 1 列。Rows と両方 null はコンパイルが ArgumentException
}

public static class Facet                               // 行 G6b
{
    public static FacetWrapSpec Wrap(CategoryRef by, int? columns = null, FacetScales scales = FacetScales.Fixed);
                                                        // columns が 1 未満、scales が定義にないなら ArgumentOutOfRangeException。default の by は ArgumentException
    public static FacetGridSpec Grid(CategoryRef? rows = null, CategoryRef? columns = null, FacetScales scales = FacetScales.Fixed);
                                                        // 両方 null は ArgumentException
}

// 行 G6c: 複数のプロットの図（要件 G-9、Issue #254）。セルに置くのは PlotSpec だけで、図は入れ子にしない
public abstract record FigureSpec : SpecNode            // 新しく作るコンストラクタは private protected
{
    public string? Title { get; init; }                 // 図の上のタイトル。null か空ならなし
    public Theme Theme { get; init; } = Theme.Light;    // 図の背景・余白・タイトルの文字。各プロットは自分の Theme で描く
    public float Spacing { get; init; } = 20;           // セルの間（DIP）。有限で 0 以上。Vega-Lite の spacing の既定と同じ
}

public sealed record ConcatFigureSpec : FigureSpec      // プロットを左から右、上から下に並べる（Vega-Lite の concat）
{
    public required IReadOnlyList<PlotSpec> Plots { get; init; }    // 1〜256 個
    public int? Columns { get; init; }                  // 1 行の数。null なら 1 行。1 以上。プロットの数より多ければプロットの数
}

public sealed record GridFigureSpec : FigureSpec        // 格子のセルに置く（matplotlib の GridSpec のまたぎ）
{
    public required int Rows { get; init; }             // 1 以上
    public required int Columns { get; init; }          // 1 以上
    public required IReadOnlyList<FigureCell> Cells { get; init; }  // 1〜256 個。格子の外に出るセルと重なるセルはコンパイルが ArgumentException
}

public sealed record FigureCell                         // 行 G6c。grid のセル。SpecNode でない値で、差分は値で比べる
{
    public required PlotSpec Plot { get; init; }
    public required int Row { get; init; }              // 0 から
    public required int Column { get; init; }           // 0 から
    public int RowSpan { get; init; } = 1;              // 1 以上
    public int ColumnSpan { get; init; } = 1;           // 1 以上
}

public static class Figure                              // 行 G6c
{
    public static ConcatFigureSpec Concat(int? columns, params PlotSpec[] plots);
                                                        // columns が 1 未満は ArgumentOutOfRangeException。null の配列か要素は ArgumentNullException、
                                                        // 0 個と 257 個以上は ArgumentException
    public static ConcatFigureSpec HConcat(params PlotSpec[] plots);    // 1 行。Concat(null, plots)
    public static ConcatFigureSpec VConcat(params PlotSpec[] plots);    // 1 列。Concat(1, plots)
    public static GridFigureSpec Grid(int rows, int columns, params FigureCell[] cells);
                                                        // rows・columns が 1 未満は ArgumentOutOfRangeException。null は ArgumentNullException、
                                                        // 0 個・257 個以上・格子の外・重なりは ArgumentException
    public static FigureCell Cell(PlotSpec plot, int row, int column, int rowSpan = 1, int columnSpan = 1);
                                                        // null の plot は ArgumentNullException、負の位置と 1 未満のまたぎは ArgumentOutOfRangeException
}

public abstract record CoordSpec : SpecNode             // 行 G10。新しく作るコンストラクタは private protected

public sealed record CartesianCoordSpec : CoordSpec     // 行 G10
{
    public bool Flip { get; init; }                     // 真なら x のデータを縦の軸（左）、y のデータを横の軸（下）に置く
}

public sealed record PolarCoordSpec : CoordSpec         // 行 G11（§4.4）
{
    public PolarTheta Theta { get; init; }              // 角度に写すデータの軸。既定は X
    public double Start { get; init; }                  // 12 時からのずれ、ラジアン、有限。Clockwise の向きに当てる
    public bool Clockwise { get; init; }                // 既定は真
    public double InnerRadius { get; init; }            // 内側の穴の半径の、外側の半径に対する割合。0 以上 1 未満
}

public enum PolarTheta { X, Y }                         // 行 G11

public sealed record Cartesian3DCoordSpec : CoordSpec   // 行 K1c（§13.2 の「行 K1」）
{
    public Camera3D Camera { get; init; }               // 箱を見る向きと射影。既定は Camera3D.Default
    public (double X, double Y, double Z) BoxRatio { get; init; }  // 箱の辺の比。既定は (1, 1, 1)。有限の正の数（検査は描くとき）
}

public static class Coord                               // 行 G10
{
    public static CartesianCoordSpec Cartesian(bool flip = false);
    public static PolarCoordSpec Polar(PolarTheta theta = PolarTheta.X, double start = 0, bool clockwise = true, double innerRadius = 0);
                                                        // 行 G11。範囲の外は ArgumentOutOfRangeException
    public static Cartesian3DCoordSpec Cartesian3D();   // 行 K1c
    public static Cartesian3DCoordSpec Cartesian3D(Camera3D camera);
}

public abstract record LayerSpec : SpecNode             // 新しく作るコンストラクタは private protected。Geom を足す口は CustomLayerSpec（行 G4）
{
    public string? Label { get; init; }                 // 凡例のラベル。null か空なら凡例に出さない（行 G3 の LineLayerSpec.Label を行 G4 で基底へ）
    public ColumnRef? ColorBy { get; init; }            // 行 G7c。色を分ける列（下の「行 G7c の色のチャネル」）。null なら分けない
    public ColumnRef? FillBy { get; init; }             // 行 G7c。塗りだけを分ける列。塗りの Geom で ColorBy より優先
    public PositionSpec? Position { get; init; }        // 行 G5a。null なら Geom の既定（下の「行 G5a の Position」）
    public StatSpec? Stat { get; init; }                // 行 G5b。null なら identity（下の「行 G5b の Stat」）
    public bool SecondaryX { get; init; }               // 行 G6a。x を PlotSpec.ScaleX2 で写す。既定は偽（主の ScaleX）
    public bool SecondaryY { get; init; }               // 行 G6a。y を PlotSpec.ScaleY2 で写す。既定は偽（主の ScaleY）
}

// 行 G5a: 層の中の要素の置き直し（要件 G-5、Issue #204）。グループは ColorBy か FillBy のカテゴリ
public abstract record PositionSpec : SpecNode          // 新しく作るコンストラクタは private protected
public sealed record IdentityPositionSpec : PositionSpec    // 置き直さない
public sealed record StackPositionSpec : PositionSpec       // 同じ x のグループを積む。正は上、負は下
public sealed record FillPositionSpec : PositionSpec        // 積んでから、x ごとの和で 1 に割る
public sealed record DodgePositionSpec : PositionSpec       // band（数の x の bar は Width）をグループの数で等分して並べる
{
    public double Padding { get; init; }                // 1 つの場所の中で空ける割合。0 以上 1 未満、既定 0
}

public static class Position                            // 行 G5a
{
    public static IdentityPositionSpec Identity { get; }
    public static StackPositionSpec Stack { get; }
    public static FillPositionSpec Fill { get; }
    public static DodgePositionSpec Dodge(double padding = 0);   // 範囲の外は ArgumentOutOfRangeException
}

// 行 G5b: 層の Stat（要件 G-4、Issue #214）。結果はワーカーが作る派生の表で、層はその上で描く
public abstract record StatSpec : SpecNode              // 新しく作るコンストラクタは private protected

public enum StatOutput { Count, Density }               // 数か密度。行 G5b の BinOutput を行 G5c で改名（Issue #222）

public sealed record BinStatSpec : StatSpec             // 数の x を区切って数える
{
    public int MaxBins { get; init; } = 10;             // 区切りの数の上限。1 以上 10,000 以下。Step を与えたら使わない
    public double? Step { get; init; }                  // 区切りの幅（x のスケールの空間）。null なら選ぶ。与えるなら有限で正
    public double? Anchor { get; init; }                // 区切りの端が通る値（x のスケールの空間）。null なら刻みの倍数。有限
    public StatOutput Output { get; init; }             // 既定は Count。密度は度数 / (n · 幅)
}

public sealed record CountStatSpec : StatSpec;          // カテゴリの x の行を数える

public sealed record SummaryStatSpec : StatSpec         // カテゴリの x ごとに y をまとめる
{
    public SummaryOp? Value { get; init; }              // bar の値。null なら Mean
    public SummaryOp? Low { get; init; }                // errorbar の下端。null なら Min
    public SummaryOp? High { get; init; }               // errorbar の上端。null なら Max
}

public enum SummaryKind { Mean, Min, Max, Quantile, Custom }

public sealed record SummaryOp                          // コンストラクタは private
{
    public static SummaryOp Mean { get; }
    public static SummaryOp Min { get; }
    public static SummaryOp Max { get; }
    public static SummaryOp Median { get; }             // Quantile(0.5)
    public static SummaryOp Quantile(double p);         // 0 以上 1 以下。外れれば ArgumentOutOfRangeException
    public static SummaryOp Custom(IStat stat);         // null は ArgumentNullException
    public SummaryKind Kind { get; }
    public double P { get; }                            // Quantile の p。ほかは 0
    public IStat? Stat { get; }                         // Custom の IStat。ほかは null
}

public interface IStat                                  // 利用者の Stat（要件 N-6）: セルごとに畳んで合わせる
{
    int StateLength { get; }                            // セルの状態の double の数。1 以上 64 以下
    void Fold(ReadOnlySpan<double> values, Span<double> state);   // セルの値の一続き（NaN を除いた、あるチャンクの分）を畳む
    void Merge(ReadOnlySpan<double> other, Span<double> state);   // 別の状態を合わせる
    double Result(ReadOnlySpan<double> state);          // 状態からセルの値
}

// 行 G5c: 残りの Stat（要件 G-4、Issue #222）
public sealed record DensityStatSpec : StatSpec         // 数の x の KDE（ガウスの核、R の density() の手順）
{
    public double? Bandwidth { get; init; }             // 帯域幅（x のスケールの空間）。null なら群ごとに bw.nrd0。与えるなら有限で正
    public double Adjust { get; init; } = 1;            // 帯域幅に掛ける倍率。有限で正
    public int Points { get; init; } = 512;             // 評価する点の数。2 以上 4,096 以下
    public StatOutput Output { get; init; } = StatOutput.Density;   // Count は密度 × 群の値の数
}

public sealed record SmoothStatSpec : StatSpec          // 数の x の窓の中の y の平均（移動平均）
{
    public required double Window { get; init; }        // 窓の幅（x のスケールの空間、time は列の単位）。有限で正
    public int Points { get; init; } = 512;             // 評価する点の数。2 以上 131,072 以下
}

public sealed record Bin2DStatSpec : StatSpec           // 数の x と y を区切ってセルを数える
{
    public BinStatSpec X { get; init; }                 // x の区切り。既定は Stat.Bin()。Output は Count に限る
    public BinStatSpec Y { get; init; }                 // y の区切り。同上
    public StatOutput Output { get; init; }             // 既定は Count。密度は数 / (n · x の幅 · y の幅)
}

public static class Stat                                // 行 G5b
{
    public static CountStatSpec Count { get; }
    public static BinStatSpec Bin(int maxBins = 10, double? step = null, double? anchor = null, StatOutput output = StatOutput.Count);
                                                        // 範囲の外は ArgumentOutOfRangeException
    public static SummaryStatSpec Summary(SummaryOp? value = null);            // bar
    public static SummaryStatSpec Summary(SummaryOp low, SummaryOp high);      // errorbar。null は ArgumentNullException
    public static DensityStatSpec Density(double? bandwidth = null, double adjust = 1, int points = 512, StatOutput output = StatOutput.Density);
                                                        // 行 G5c。範囲の外は ArgumentOutOfRangeException
    public static SmoothStatSpec Smooth(double window, int points = 512);       // 行 G5c。範囲の外は ArgumentOutOfRangeException
    public static Bin2DStatSpec Bin2D(BinStatSpec? x = null, BinStatSpec? y = null, StatOutput output = StatOutput.Count);
                                                        // 行 G5c。null の軸は Stat.Bin()。Output が Count でない軸は ArgumentException。output が定義にないなら ArgumentOutOfRangeException
}

public sealed record LineLayerSpec : LayerSpec
{
    public required ColumnRef X { get; init; }          // UniformColumn か、単調非減少で NaN のない Column<T>（Stat の層は並びを問わない）
    public ColumnRef Y { get; init; }                   // Column<T>。行 G5c から required でない（density の Stat の層は持たない）
    public StrokeSpec Style { get; init; }              // 行 G7a から StrokeSpec。既定は色なし（テーマのパレット）、太さ 1、破線なし。太さと破線は DIP（行 G3、§4.6）
    public ColumnRef? Group { get; init; }              // 行 R3g。色を付けずに系列に分けるカテゴリの列（下の「行 R3g の Group」）。null なら分けない
}

// 行 G7a: 仕様の線。LineStyle（描画の型、§5.1）と同じメンバーで、色だけが null を取れる（Issue #153）
public readonly record struct StrokeSpec(Color? Color, float Width = 1, LineDash? Dash = null)
{
    public LineJoin Join { get; init; }                 // 行 R4 と同じ既定（丸）
    public LineCap Cap { get; init; }
    public float MiterLimit { get; init; } = 4;
}

// 行 G4: 数の列の Geom（§5.5.3、Issue #120）。チャネルは ColumnRef、線の太さと破線と ErrorBar の端の幅は DIP
public enum StepMode { After, Before, Middle }         // After: 横に進んでから縦、Before: 縦から横、Middle: 2 点の中点で縦

public sealed record StepLayerSpec : LayerSpec
{
    public required ColumnRef X { get; init; }          // 単調非減少（LineLayerSpec と同じ）
    public ColumnRef Y { get; init; }                   // Column<T>。行 G5b から required でない（bin の Stat の層は持たない）
    public StrokeSpec Style { get; init; }              // 既定は色なし、太さ 1
    public StepMode Mode { get; init; }                 // 既定は After
    public ColumnRef? Group { get; init; }              // 行 R3g。LineLayerSpec と同じ
}

public sealed record AreaLayerSpec : LayerSpec
{
    public required ColumnRef X { get; init; }          // 単調非減少
    public ColumnRef Y { get; init; }                   // Column<T>。行 G5b から required でない（bin の Stat の層は持たない）
    public Color? Fill { get; init; }                   // 行 G7a から Color?。null ならパレットの色をアルファ 128 で
    public double Baseline { get; init; }               // 塗りの下の端の y（データの単位）。既定 0、有限
    public StrokeSpec? Outline { get; init; }           // y の線。null なら描かない。色が null ならパレットの色（不透明）
}

public sealed record BandLayerSpec : LayerSpec
{
    public required ColumnRef X { get; init; }          // 単調非減少
    public required ColumnRef YMin { get; init; }       // Column<T>
    public required ColumnRef YMax { get; init; }       // Column<T>
    public Color? Fill { get; init; }                   // null ならパレットの色をアルファ 128 で
    public StrokeSpec? Outline { get; init; }           // YMin と YMax の線
}

public sealed record BarLayerSpec : LayerSpec
{
    public required ColumnRef X { get; init; }          // 単調非減少
    public ColumnRef Y { get; init; }                   // Column<T>。行 G5b から required でない（bin と count の Stat の層は持たない）
    public Color? Fill { get; init; }                   // null ならパレットの色（不透明）
    public double Baseline { get; init; }               // 棒の根元の y。既定 0、有限
    public double? Width { get; init; }                 // データの単位。null なら既定（§5.5.3）、与えるなら有限で正
}

public sealed record RectLayerSpec : LayerSpec
{
    public ColumnRef XMin { get; init; }                // 4 つとも数の列（Column<T> か UniformColumn）。行 G5c から required でない
    public ColumnRef XMax { get; init; }                // （bin 2D の Stat の層は x を XMin、y を YMin に持ち、XMax と YMax は default か同じ列）
    public ColumnRef YMin { get; init; }
    public ColumnRef YMax { get; init; }
    public Color? Fill { get; init; }                   // null ならパレットの色（不透明）
}

public sealed record RuleLayerSpec : LayerSpec
{
    public ColumnRef X { get; init; }                   // 縦の線の x。X か Y のちょうど 1 つが default でない
    public ColumnRef Y { get; init; }                   // 横の線の y。どちらも単調非減少
    public StrokeSpec Style { get; init; }
}

public sealed record SegmentLayerSpec : LayerSpec
{
    public required ColumnRef X { get; init; }          // 4 つとも数の列
    public required ColumnRef Y { get; init; }
    public required ColumnRef XEnd { get; init; }
    public required ColumnRef YEnd { get; init; }
    public StrokeSpec Style { get; init; }
}

public sealed record PointLayerSpec : LayerSpec          // 行 R3a。散布の点（§5.5.2）
{
    public required ColumnRef X { get; init; }
    public required ColumnRef Y { get; init; }
    public Color? Color { get; init; }                  // null は系列の色
    public float Size { get; init; } = 6;               // 直径、DIP。0 より大きく 512 以下。SizeBy があれば使わない
    public MarkerShape Shape { get; init; } = MarkerShape.Circle;   // 注釈と同じ列挙。ShapeBy があれば使わない
    public double Opacity { get; init; } = 1;           // 0 以上 1 以下。点の色のアルファに掛ける
    public ColumnRef? SizeBy { get; init; }             // 行 R3f。数の列。点ごとの直径を ScaleSize で決める
    public ColumnRef? ShapeBy { get; init; }            // 行 R3f。カテゴリの列。点ごとの形を ScaleShape で決める
    public PointDraw Draw { get; init; } = PointDraw.Auto;   // 行 R3b1。生の点と密度の切り替え（§5.5.2「行 R3b1 の密度と切り替え」）
    public long DensityThreshold { get; init; } = 10_000_000;   // 行 R3b1。Auto で密度にする画面内の点の数。1 以上。行 R3b2 から、Auto が生の点で描く点の数の上限（それ以下の画面は予測時間で決める。1 つのパネルに重なる Auto の層は、点の数の和で比べる、§5.5.2）
    public DensityNorm DensityNorm { get; init; } = DensityNorm.Log;   // 行 R3b1。ビンの数の写し方
    public ColorMap? DensityMap { get; init; }          // 行 R3b1。null なら層の色の濃淡。写像を与えれば、その色。カテゴリの ColorBy では取らない（行 R3d1）
}

public enum PointDraw { Auto, Points, Density }         // 行 R3b1。Auto は画面内の点の数で切り替える
public enum DensityNorm { Log, Linear, Cbrt }           // 行 R3b1。ビンの数 c と濃さの上端 m で、t = log(1 + c) / log(1 + m)、c / m、∛c / ∛m

public sealed record ErrorBarLayerSpec : LayerSpec
{
    public required ColumnRef X { get; init; }          // 単調非減少
    public required ColumnRef YMin { get; init; }       // Column<T>
    public required ColumnRef YMax { get; init; }       // Column<T>
    public StrokeSpec Style { get; init; }
    public float CapWidth { get; init; }                // 端の横線の幅、DIP。既定 6、有限で 0 以上（0 は端なし）
}

// 行 G8: データの文字列のラベル（§5.5.3、Issue #184）。プロットの text の層の行の総和は 4,096 まで
public sealed record TextLayerSpec : LayerSpec
{
    public required ColumnRef X { get; init; }          // 数の列か、カテゴリの列（band の真ん中に置く）。並びは求めない
    public required ColumnRef Y { get; init; }          // 数の列
    public required ColumnRef Text { get; init; }       // ラベル。カテゴリの列（名前）か、数の列（Format で文字列にする）
    public TickFormatter? Format { get; init; }         // 数のラベルの書式。null なら "G6"・インバリアントカルチャ。カテゴリの列には使わない
    public Color? Color { get; init; }                  // null なら系列の色（不透明）
    public float Size { get; init; } = 12;              // 文字の大きさ、DIP。有限で 0 より大きく 512 以下
    public TextAlign Horizontal { get; init; } = TextAlign.Center;     // 基準点に当てる箱の横の点
    public TextBaseline Vertical { get; init; } = TextBaseline.Middle; // 基準点に当てる箱の縦の点
    public float OffsetX { get; init; }                 // 基準点からのずらし、DIP。右が正。有限
    public float OffsetY { get; init; }                 // 上が正。有限
    public TextRotation Rotation { get; init; }         // 既定は None
}

// 行 G9: ラスタ（§3.7、§5.5.3、Issue #196）。Raster を直接持つ（要素の数が表の列の長さと合わないため）
public enum RasterOrigin { Upper, Lower }               // 行 0 を画像の上の辺に置くか、下の辺に置くか
public enum RasterInterpolation { Nearest, Bilinear }   // テクセルが画素より大きいときの読み方

public readonly record struct RasterExtent(double Left, double Right, double Bottom, double Top);   // データの単位。画像の左右と上下の辺

public sealed record ImageLayerSpec : LayerSpec
{
    public required Raster Raster { get; init; }
    public RasterExtent? Extent { get; init; }          // null なら (−0.5, 幅 − 0.5, −0.5, 高さ − 0.5)
    public RasterOrigin Origin { get; init; }           // 既定は Upper
    public RasterInterpolation Interpolation { get; init; }   // 既定は Nearest
    public double Opacity { get; init; } = 1;           // 0 以上 1 以下
}

public sealed record CustomLayerSpec : LayerSpec        // 利用者の Geom（§5.5.3）
{
    public CustomLayerSpec(IGeom geom);                 // null は ArgumentNullException
    public IGeom Geom { get; }
}

public interface IGeom                                   // Geom を足す口（行 G4、要件 N-6）
{
    void Learn(GeomRanges ranges);                      // domain を学ぶとき 1 回。x と y の値の範囲を足す
    void Record(GeomFrame frame, RenderList list);      // 記録するたびに 1 回。パネルに記録する
}

public sealed class GeomRanges                           // 計画が 1 つ持って使い回す
{
    public void AddX(double min, double max);           // 有限で min ≤ max。外れれば ArgumentException
    public void AddY(double min, double max);
    public void AddX(long min, long max);               // long の列（日時）を正確に
    public void AddY(long min, long max);
}

public sealed class GeomFrame                            // 計画が 1 つ持って使い回す。Record の外では InvalidOperationException
{
    public int Left { get; }                            // パネルの整数の矩形（物理画素、§4.6）
    public int Top { get; }
    public int Width { get; }
    public int Height { get; }
    public float Scale { get; }                         // DIP から物理画素への倍率
    public double PixelX(double value);                 // データの値を描画先の物理画素へ。スケールの変換・reverse・clamp を当てる
    public double PixelY(double value);                 // 写した値が有限でなければ NaN
    public double PixelX(long value);                   // long の値を原点からの正確な差で（§3.6）
    public double PixelY(long value);
    public bool Flipped { get; }                        // 行 G10。真なら PixelX は縦の座標、PixelY は横の座標
    public void Map(double x, double y, out double pixelX, out double pixelY);   // 行 G10。データの点を描画先の点（横, 縦）へ
    public bool Polar { get; }                          // 行 G11。真なら PixelX・PixelY は伸ばした空間の画素（§4.4）
    public Color SeriesColor { get; }                   // 行 G7a。この層に当たるテーマのパレットの色（§4.7）
    public double BandX(int category);                  // 行 G7b。x が band のとき、カテゴリの band の始まりの画素（PixelX と同じ向きと空間）
    public double BandWidth { get; }                    // 行 G7b。band の幅の画素。x が band でなければ、どちらも InvalidOperationException
                                                        // x が band のとき、PixelX（double と long）と Map は InvalidOperationException（カテゴリは BandX で読む）
}

// 行 G7a: 名前つきの色とパレット（Issue #153）
public static class Colors                              // CSS Color Module Level 4 の名前つきの色、148 色（AliceBlue〜YellowGreen、Gray と Grey の両方）
{
    public static Color AliceBlue { get; }              // (240, 248, 255, 255)。以下、表の順
    // …
}

public sealed class Palette : IEquatable<Palette>       // 不変の色の並び。中身で比べる
{
    public Palette(params ReadOnlySpan<Color> colors);  // 1 色以上。0 色なら ArgumentException
    public int Count { get; }
    public Color this[int index] { get; }               // 0 ≤ index < Count。外れれば ArgumentOutOfRangeException
}

public static class Palettes                            // 質的なパレット
{
    public static Palette Tab10 { get; }                // matplotlib の tab10（d3 の category10 と同じ）。テーマの既定
    public static Palette Tableau10 { get; }            // Tableau 10（d3 の schemeTableau10）
    public static Palette Set1 { get; }                 // ColorBrewer（d3 の schemeSet1、以下同じ）
    public static Palette Set2 { get; }
    public static Palette Dark2 { get; }
    public static Palette Paired { get; }
    public static Palette OkabeIto { get; }             // Okabe & Ito の 8 色
}

// 行 G7c: 連続の色の写像（Issue #168）。256 色の表
public sealed class ColorMap : IEquatable<ColorMap>     // 不変。中身で比べる
{
    public ColorMap(params ReadOnlySpan<Color> colors); // 2 色以上（1 色以下は ArgumentException）。等間隔に置き、256 段に線形に補間する
    public int Count { get; }                           // 256
    public Color this[int index] { get; }               // 0 ≤ index < 256。外れれば ArgumentOutOfRangeException
    public Color Map(double t);                         // 位置 ⌊t · 256⌋（t = 1 は 255）。t < 0 は最初、t > 1 は最後の色。NaN は透明 (0, 0, 0, 0)
}

public static class ColorMaps                           // matplotlib の写像（値の出どころは下の「行 G7c の色のチャネル」）
{
    public static ColorMap Viridis { get; }             // 知覚的に一様。sequential の既定
    public static ColorMap Plasma { get; }
    public static ColorMap Inferno { get; }
    public static ColorMap Magma { get; }
    public static ColorMap Cividis { get; }
    public static ColorMap Blues { get; }               // ColorBrewer の 1 色相の連続
    public static ColorMap Greens { get; }
    public static ColorMap Oranges { get; }
    public static ColorMap Reds { get; }
    public static ColorMap RdBu { get; }                // ColorBrewer の発散。diverging の既定
    public static ColorMap BrBG { get; }
    public static ColorMap PuOr { get; }
}

public abstract record ScaleSpec : SpecNode             // 新しく作るコンストラクタは private protected

// 行 G2: 連続の位置のスケール。reverse と clamp はすべてが持つ（Issue #94）
public abstract record ContinuousScaleSpec : ScaleSpec  // 新しく作るコンストラクタは private protected
{
    public bool Reverse { get; init; }                  // 写像の向きを反対にする（x は右から左、y は上から下）
    public bool Clamp { get; init; }                    // domain の外の値を domain の端に寄せて描く
    public string? Title { get; init; }                 // 行 G3。軸のタイトル。null か空ならなし
    public bool Nice { get; init; }                     // 行 G3。学習した domain を外側の目盛りまで広げる（§4.6）。既定は偽
    public AxisSide? Side { get; init; }                // 行 G6a。軸を置く側。null なら既定（主の x は下、主の y は左、二次は主の反対）
    public SecondaryAxisSpec? SecondaryAxis { get; init; }  // 行 G6a。主の軸の変換の軸を反対の側に。null ならなし。time のスケールは取らない
}

// 行 G6a: 軸の置き場所と、主の軸の変換の軸（Issue #230）
public enum AxisSide { Bottom, Top, Left, Right }       // x は Bottom か Top、y は Left か Right

public sealed record SecondaryAxisSpec : SpecNode       // 主のスケールと同じ写像のまま、変換した値の目盛りを反対の側に出す
{
    public IScale? Transform { get; init; }             // 主のデータの値 → 軸の値。狭義に単調。null なら写し（ggplot2 の dup_axis）
    public string? Title { get; init; }                 // 軸のタイトル。null か空ならなし
    public TickFormatter? TickFormat { get; init; }     // null なら既定の書式（§4.6）
}

public sealed record LinearScaleSpec : ContinuousScaleSpec
{
    public (double Min, double Max)? Domain { get; init; }      // null なら学習する（§4.2）
    public bool Zero { get; init; }                             // 学習した domain を 0 を含むまで広げる
    public TickFormatter? TickFormat { get; init; }             // 行 G3。null なら既定の書式（§4.6）
    public LinearScaleSpec WithDomain(double min, double max);  // 有限で min < max、max − min も有限（§4.8 の「範囲の幅」）。外れれば ArgumentException
}

public sealed record LogScaleSpec : ContinuousScaleSpec          // log10（行 G2）
{
    public (double Min, double Max)? Domain { get; init; }
    public TickFormatter? TickFormat { get; init; }             // 行 G3
    public LogScaleSpec WithDomain(double min, double max);     // 有限で 0 < min < max。外れれば ArgumentException
}

public sealed record SymlogScaleSpec : ContinuousScaleSpec       // sign(v) · log10(1 + |v| / C)（行 G2）
{
    public double Constant { get; }                             // C。有限で正（Scale.Symlog が確かめる）
    public (double Min, double Max)? Domain { get; init; }
    public bool Zero { get; init; }
    public TickFormatter? TickFormat { get; init; }             // 行 G3
    public SymlogScaleSpec WithDomain(double min, double max);
}

public sealed record PowScaleSpec : ContinuousScaleSpec          // sign(v) · |v|^k（行 G2）
{
    public double Exponent { get; }                             // k。有限で正（Scale.Pow が確かめる）
    public (double Min, double Max)? Domain { get; init; }
    public bool Zero { get; init; }
    public TickFormatter? TickFormat { get; init; }             // 行 G3
    public PowScaleSpec WithDomain(double min, double max);
}

public enum TimeUnit { Ticks, Nanoseconds, Microseconds, Milliseconds, Seconds }   // Ticks は 100 ns（行 G2）

public sealed record TimeScaleSpec : ContinuousScaleSpec         // long の日時の列（行 G2、§3.1）
{
    public TimeUnit Unit { get; }
    public DateTime Epoch { get; }                              // 値 0 の日時。既定は Ticks なら 0001 年、ほかは Unix 起点
    public (long Min, long Max)? Domain { get; init; }          // 列の単位
    public TimeTickFormatter? TickFormat { get; init; }         // 行 G3。null なら既定の書式（§4.6）
    public TimeScaleSpec WithDomain(long min, long max);        // min < max。外れれば ArgumentException
    public TimeScaleSpec WithDomain(DateTime min, DateTime max);// 単位に直して外向きに丸める。直せなければ ArgumentOutOfRangeException
}

public sealed record TransformScaleSpec : ContinuousScaleSpec    // 利用者の変換（行 G2）
{
    public IScale Transform { get; }
    public (double Min, double Max)? Domain { get; init; }
    public TickFormatter? TickFormat { get; init; }             // 行 G3
    public TransformScaleSpec WithDomain(double min, double max);
}

// 行 G3: 目盛りの書式（§4.6）。確保しない形で、destination（64 文字）に書き、収まれば真
public delegate bool TickFormatter(double value, Span<char> destination, out int charsWritten);
public delegate bool TimeTickFormatter(long value, TimeInterval boundary, Span<char> destination, out int charsWritten);
                                                        // value は列の単位、boundary は目盛りが乗る最も粗い暦の境
public enum TimeInterval { Year, Month, Day, Hour, Minute, Second, Millisecond, Microsecond, Nanosecond }

public static class ScaleSpecExtensions                 // 行 G3
{
    public static T WithTitle<T>(this T scale, string? title) where T : ContinuousScaleSpec;   // scale with { Title = title }。null の scale は ArgumentNullException
    public static BandScaleSpec WithTitle(this BandScaleSpec scale, string? title);           // 行 G7b
    public static OrdinalScaleSpec WithTitle(this OrdinalScaleSpec scale, string? title);     // 行 G7c。連続の色のタイトルは中のスケールに入れる
    public static SizeScaleSpec WithRange(this SizeScaleSpec scale, float min, float max);     // 行 R3f。直径、DIP。0 < min ≤ max ≤ 512（外れれば ArgumentOutOfRangeException）
    public static ShapeScaleSpec WithShapes(this ShapeScaleSpec scale, params ReadOnlySpan<MarkerShape> shapes);   // 行 R3f。1 個以上の、名前のある、重ならない形
    public static ShapeScaleSpec WithTitle(this ShapeScaleSpec scale, string? title);          // 行 R3f。大きさのタイトルは中のスケールに入れる
    public static T WithAxisSide<T>(this T scale, AxisSide side) where T : ContinuousScaleSpec; // 行 G6a。定義にない side は ArgumentOutOfRangeException
    public static BandScaleSpec WithAxisSide(this BandScaleSpec scale, AxisSide side);        // 行 G6a
    public static T WithSecondaryAxis<T>(this T scale, IScale? transform = null, string? title = null) where T : ContinuousScaleSpec;
                                                        // 行 G6a。TimeScaleSpec は ArgumentException（下の「行 G6a の軸」）
}

public interface IScale                                 // 位置のスケールの変換を足す口（行 G2、要件 N-6）
{
    void Forward(ReadOnlySpan<double> values, Span<double> destination);   // データ → スケールの空間。狭義に単調増加
    void Inverse(ReadOnlySpan<double> values, Span<double> destination);   // スケールの空間 → データ
}

public static class Scale
{
    public static LinearScaleSpec Linear();
    public static LogScaleSpec Log();
    public static SymlogScaleSpec Symlog(double constant = 1);
    public static PowScaleSpec Pow(double exponent);
    public static PowScaleSpec Sqrt();                                                   // Pow(0.5)
    public static TimeScaleSpec Time(TimeUnit unit = TimeUnit.Ticks, DateTime? epoch = null);
    public static TransformScaleSpec Transform(IScale transform);
    public static BandScaleSpec Band(double paddingInner = 0.1, double paddingOuter = 0.05, double align = 0.5);
                                                        // 行 G7b。3 つとも 0 以上 1 以下、外れれば ArgumentOutOfRangeException
    public static OrdinalScaleSpec Ordinal(Palette? palette = null);                                   // 行 G7c。null ならテーマのパレット
    public static SequentialScaleSpec Sequential(ColorMap? map = null, ContinuousScaleSpec? scale = null);
                                                        // 行 G7c。null なら viridis と Scale.Linear()
    public static DivergingScaleSpec Diverging(ColorMap? map = null, double? mid = null, ContinuousScaleSpec? scale = null);
                                                        // 行 G7c。null なら RdBu、domain の真ん中、Scale.Linear()。mid は有限（外れれば ArgumentOutOfRangeException）
    public static SizeScaleSpec Size(ContinuousScaleSpec? scale = null);   // 行 R3f。null なら Scale.Linear()。直径の範囲は 2〜16 DIP
    public static ShapeScaleSpec Shape();                                   // 行 R3f。形の並びは Circle・Square・Triangle・Diamond・Cross・X
}

public abstract record ColorScaleSpec : ScaleSpec       // 行 G7c。色のスケール（§4.2）。新しく作るコンストラクタは private protected

public sealed record OrdinalScaleSpec : ColorScaleSpec  // カテゴリの色。コンストラクタは internal
{
    public Palette? Palette { get; init; }              // null ならテーマのパレット（Theme.Palette）
    public string? Title { get; init; }                 // 凡例のタイトル
}

public sealed record SequentialScaleSpec : ColorScaleSpec   // 数の色。コンストラクタは internal
{
    public ColorMap Map { get; init; }
    public ContinuousScaleSpec Scale { get; init; }     // 変換・domain・reverse・nice・タイトル（カラーバーのタイトル）を持つ。Clamp は使わない（domain の外は端の色）
}                                                       // 型の中では Scale がこのプロパティを指すので、静的クラスは HyperPlot.Scale と書く

public sealed record DivergingScaleSpec : ColorScaleSpec    // 中点で分かれる数の色。コンストラクタは internal
{
    public ColorMap Map { get; init; }
    public double? Mid { get; init; }                   // 中点（データの単位）。null ならスケールの空間で domain の真ん中
    public ContinuousScaleSpec Scale { get; init; }
}

public sealed record SizeScaleSpec : ScaleSpec          // 行 R3f。点の大きさのスケール（§4.2）。コンストラクタは internal
{
    public ContinuousScaleSpec Scale { get; init; }     // 変換、domain、タイトル、目盛りの書式
    public float RangeMin { get; init; } = 2;           // domain の下端の直径、DIP
    public float RangeMax { get; init; } = 16;          // domain の上端の直径、DIP
}

public sealed record ShapeScaleSpec : ScaleSpec         // 行 R3f。点の形のスケール（§4.2）。コンストラクタは internal
{
    public IReadOnlyList<MarkerShape> Shapes { get; init; }   // カテゴリ i の形は Shapes[i]
    public string? Title { get; init; }
}

public sealed record BandScaleSpec : ScaleSpec          // 行 G7b。カテゴリの位置のスケール（§4.2）。コンストラクタは internal
{
    public double PaddingInner { get; init; }           // 既定 0.1（Vega-Lite の bar の既定）
    public double PaddingOuter { get; init; }           // 既定 0.05（内側の半分）
    public double Align { get; init; }                  // 既定 0.5。外側の余白の左右の割り振り
    public bool Reverse { get; init; }
    public string? Title { get; init; }                 // 軸のタイトル。ScaleSpecExtensions.WithTitle(BandScaleSpec, string?) で入れる
    public AxisSide? Side { get; init; }                // 行 G6a。軸を置く側（x の band は Bottom か Top）。null なら下
}

public static class Plot
{
    public static PlotBuilder Create(DataTable data);
}

public sealed class PlotBuilder
{
    public PlotBuilder Line<TX, TY>(ColumnRef<TX> x, ColumnRef<TY> y, Action<LineBuilder>? configure = null)
        where TX : unmanaged, INumber<TX>
        where TY : unmanaged, INumber<TY>;
    public PlotBuilder Line<TY>(CategoryRef x, ColumnRef<TY> y, Action<LineBuilder>? configure = null);
                                                        // 行 R3e1。番号の順に結ぶ（§5.5.3）。列の検査は Bar(CategoryRef, …) と同じ
    public PlotBuilder ScaleX(ScaleSpec scale);
    public PlotBuilder ScaleY(ScaleSpec scale);
    // 行 G4: TX・TY は Line と同じ制約（unmanaged, INumber<T>）。configure の値は LineStyle の検査を通す
    public PlotBuilder Step<TX, TY>(ColumnRef<TX> x, ColumnRef<TY> y, StepMode mode = StepMode.After, Action<LineBuilder>? configure = null);
    public PlotBuilder Step<TY>(CategoryRef x, ColumnRef<TY> y, StepMode mode = StepMode.After, Action<LineBuilder>? configure = null);
                                                        // 行 R3e1。曲がり角は band の真ん中の間（§5.5.3）
    public PlotBuilder Area<TX, TY>(ColumnRef<TX> x, ColumnRef<TY> y, double baseline = 0, Action<AreaBuilder>? configure = null);
    public PlotBuilder Band<TX, TY>(ColumnRef<TX> x, ColumnRef<TY> yMin, ColumnRef<TY> yMax, Action<AreaBuilder>? configure = null);
    public PlotBuilder Bar<TX, TY>(ColumnRef<TX> x, ColumnRef<TY> y, double baseline = 0, double? width = null, Action<FillBuilder>? configure = null);
    public PlotBuilder Bar<TY>(CategoryRef x, ColumnRef<TY> y, double baseline = 0, Action<FillBuilder>? configure = null);
                                                        // 行 G7b。棒の幅は band の幅（Width は null）
    public PlotBuilder Rect<TX, TY>(ColumnRef<TX> xMin, ColumnRef<TX> xMax, ColumnRef<TY> yMin, ColumnRef<TY> yMax, Action<FillBuilder>? configure = null);
    public PlotBuilder Point<TX, TY>(ColumnRef<TX> x, ColumnRef<TY> y, Action<PointBuilder>? configure = null);   // 行 R3a
    public PlotBuilder Point<TY>(CategoryRef x, ColumnRef<TY> y, Action<PointBuilder>? configure = null);   // 行 R3e1。band の真ん中
    public PlotBuilder VRule<T>(ColumnRef<T> x, Action<LineBuilder>? configure = null);
    public PlotBuilder HRule<T>(ColumnRef<T> y, Action<LineBuilder>? configure = null);
    public PlotBuilder Segment<TX, TY>(ColumnRef<TX> x, ColumnRef<TY> y, ColumnRef<TX> xEnd, ColumnRef<TY> yEnd, Action<LineBuilder>? configure = null);
    public PlotBuilder ErrorBar<TX, TY>(ColumnRef<TX> x, ColumnRef<TY> yMin, ColumnRef<TY> yMax, float capWidth = 6, Action<LineBuilder>? configure = null);
    public PlotBuilder ErrorBar<TY>(CategoryRef x, ColumnRef<TY> yMin, ColumnRef<TY> yMax, float capWidth = 6, Action<LineBuilder>? configure = null);
                                                        // 行 G5a。カテゴリごとに 1 本（§5.5.3）
    public PlotBuilder VRule(CategoryRef x, Action<LineBuilder>? configure = null);   // 行 G5a。行のあるカテゴリの band の真ん中
    public PlotBuilder Histogram<TX>(ColumnRef<TX> x, BinStatSpec? bin = null, Action<FillBuilder>? configure = null);
                                                        // 行 G5b。bar と bin。bin が null なら Stat.Bin()
    public PlotBuilder Count(CategoryRef x, Action<FillBuilder>? configure = null);   // 行 G5b。カテゴリの x の bar と count
    public PlotBuilder Summary<TY>(CategoryRef x, ColumnRef<TY> y, SummaryOp? value = null, Action<FillBuilder>? configure = null);
                                                        // 行 G5b。カテゴリの x の bar と summary（既定は Mean）
    public PlotBuilder SummaryRange<TY>(CategoryRef x, ColumnRef<TY> y, SummaryOp? low = null, SummaryOp? high = null, float capWidth = 6, Action<LineBuilder>? configure = null);
                                                        // 行 G5b。カテゴリの x の errorbar と summary（既定は Min と Max）
    public PlotBuilder Density<TX>(ColumnRef<TX> x, DensityStatSpec? density = null, Action<LineBuilder>? configure = null);
                                                        // 行 G5c。line と density。density が null なら Stat.Density()
    public PlotBuilder Smooth<TX, TY>(ColumnRef<TX> x, ColumnRef<TY> y, double window, int points = 512, Action<LineBuilder>? configure = null);
                                                        // 行 G5c。line と Stat.Smooth(window, points)
    public PlotBuilder Bin2D<TX, TY>(ColumnRef<TX> x, ColumnRef<TY> y, Bin2DStatSpec? bin = null);
                                                        // 行 G5c。rect と bin 2D。bin が null なら Stat.Bin2D()
    public PlotBuilder Custom(IGeom geom, string? label = null);
    // 行 G8: x は数の列かカテゴリの列、ラベルはカテゴリの列か数の列の 4 通り。TX・TY・TL は Line と同じ制約
    public PlotBuilder Text<TX, TY, TL>(ColumnRef<TX> x, ColumnRef<TY> y, ColumnRef<TL> text, Action<TextBuilder>? configure = null);
    public PlotBuilder Text<TX, TY>(ColumnRef<TX> x, ColumnRef<TY> y, CategoryRef text, Action<TextBuilder>? configure = null);
    public PlotBuilder Text<TY, TL>(CategoryRef x, ColumnRef<TY> y, ColumnRef<TL> text, Action<TextBuilder>? configure = null);
    public PlotBuilder Text<TY>(CategoryRef x, ColumnRef<TY> y, CategoryRef text, Action<TextBuilder>? configure = null);
    public PlotBuilder Image(Raster raster, Action<ImageBuilder>? configure = null);   // 行 G9。null は ArgumentNullException
    public PlotBuilder Title(string? title);            // 行 G3
    public PlotBuilder Theme(Theme theme);              // 行 G3。null は ArgumentNullException
    public PlotBuilder Coord(CoordSpec coord);          // 行 G10。null は ArgumentNullException
    public PlotBuilder ScaleColor(ColorScaleSpec scale);// 行 G7c。null は ArgumentNullException
    public PlotBuilder ScaleSize(SizeScaleSpec scale);  // 行 R3f。null は ArgumentNullException
    public PlotBuilder ScaleShape(ShapeScaleSpec scale);// 行 R3f。null は ArgumentNullException
    public PlotBuilder ScaleX2(ContinuousScaleSpec scale);  // 行 G6a。null は ArgumentNullException
    public PlotBuilder ScaleY2(ContinuousScaleSpec scale);  // 行 G6a。null は ArgumentNullException
    public PlotBuilder FacetWrap(CategoryRef by, int? columns = null, FacetScales scales = FacetScales.Fixed);   // 行 G6b。Facet.Wrap と同じ検査
    public PlotBuilder FacetGrid(CategoryRef? rows = null, CategoryRef? columns = null, FacetScales scales = FacetScales.Fixed);
                                                        // 行 G6b。Facet.Grid と同じ検査。どちらも別の表の列は ArgumentException
    public PlotSpec Build();
}

public sealed class LineBuilder
{
    public LineBuilder ColorBy(CategoryRef category);   // 行 G7c。カテゴリで系列に分ける
    public LineBuilder ColorBy<T>(ColumnRef<T> values) where T : unmanaged, INumber<T>;   // 行 R3e6。rule・segment・errorbar の要素ごとの連続の色。line・step と Stat の層はコンパイルが拒む
    public LineBuilder Group(CategoryRef category);     // 行 R3g。line と step だけ。rule・segment・errorbar・Density・Smooth に渡すと ArgumentException
    public LineBuilder Color(Color color);
    public LineBuilder Width(float width);              // DIP（行 G3）
    public LineBuilder Dash(LineDash? dash);            // DIP（行 G3）。8 区間は LineDash.Of で（行 R4）。null で破線なし
    public LineBuilder Join(LineJoin join);             // 行 R4
    public LineBuilder Cap(LineCap cap);                // 行 R4
    public LineBuilder MiterLimit(float limit);         // 行 R4
    public LineBuilder Label(string? label);            // 行 G3
    public LineBuilder Position(PositionSpec position); // 行 G5a。errorbar と縦の rule の dodge。null は ArgumentNullException
    public LineBuilder SecondaryX();   // 行 G6a。層を ScaleX2 に載せる
    public LineBuilder SecondaryY();   // 行 G6a。層を ScaleY2 に載せる
}

public sealed class AreaBuilder                          // 行 G4。Area と Band
{
    public AreaBuilder Fill(Color color);
    public AreaBuilder Outline(LineStyle? outline);     // DIP。null なら縁なし
    public AreaBuilder Label(string? label);
    public AreaBuilder ColorBy(CategoryRef category);   // 行 G7c。塗りと縁
    public AreaBuilder FillBy(CategoryRef category);    // 行 G7c。塗りだけ
    public AreaBuilder Position(PositionSpec position); // 行 G5a。area の stack と fill。null は ArgumentNullException
    public AreaBuilder SecondaryX();   // 行 G6a。層を ScaleX2 に載せる
    public AreaBuilder SecondaryY();   // 行 G6a。層を ScaleY2 に載せる
}

public sealed class FillBuilder                          // 行 G4。Bar と Rect
{
    public FillBuilder Fill(Color color);
    public FillBuilder Label(string? label);
    public FillBuilder ColorBy(CategoryRef category);   // 行 G7c。カテゴリで系列に分ける
    public FillBuilder ColorBy<T>(ColumnRef<T> values) where T : unmanaged, INumber<T>;   // 行 G7c。要素ごとの連続の色
    public FillBuilder Position(PositionSpec position); // 行 G5a。bar の stack・fill・dodge。null は ArgumentNullException
    public FillBuilder SecondaryX();   // 行 G6a。層を ScaleX2 に載せる
    public FillBuilder SecondaryY();   // 行 G6a。層を ScaleY2 に載せる
}

public sealed class PointBuilder                         // 行 R3a。Point
{
    public PointBuilder Color(Color color);
    public PointBuilder Size(float size);               // 直径、DIP
    public PointBuilder Shape(MarkerShape shape);
    public PointBuilder Opacity(double opacity);        // 0 以上 1 以下
    public PointBuilder Label(string? label);
    public PointBuilder ColorBy(CategoryRef category);  // カテゴリで部分に分ける
    public PointBuilder ColorBy<T>(ColumnRef<T> values) where T : unmanaged, INumber<T>;   // 点ごとの連続の色。行の数が 131,072 以下の層だけ
    public PointBuilder SizeBy<T>(ColumnRef<T> values) where T : unmanaged, INumber<T>;    // 行 R3f。点ごとの大きさ。行の数が 131,072 以下の層だけ
    public PointBuilder ShapeBy(CategoryRef category);  // 行 R3f。点ごとの形
    public PointBuilder Draw(PointDraw draw);           // 行 R3b1。名前のない値は ArgumentOutOfRangeException
    public PointBuilder Density(DensityNorm norm = DensityNorm.Log, ColorMap? map = null, long threshold = 10_000_000);
                                                        // 行 R3b1。threshold が 1 未満、norm が名前のない値は ArgumentOutOfRangeException
    public PointBuilder SecondaryX();
    public PointBuilder SecondaryY();
}

public sealed class TextBuilder                          // 行 G8。Text
{
    public TextBuilder Color(Color color);
    public TextBuilder Size(float size);                // DIP
    public TextBuilder Align(TextAlign horizontal, TextBaseline vertical);
    public TextBuilder Offset(float x, float y);        // DIP。右と上が正
    public TextBuilder Rotation(TextRotation rotation);
    public TextBuilder Format(TickFormatter? format);   // 数のラベルの書式。null で既定
    public TextBuilder Label(string? label);
    public TextBuilder ColorBy(CategoryRef category);   // カテゴリだけ（数の列は取らない）
    public TextBuilder SecondaryX();   // 行 G6a。層を ScaleX2 に載せる
    public TextBuilder SecondaryY();   // 行 G6a。層を ScaleY2 に載せる
}

public sealed class ImageBuilder                         // 行 G9。Image
{
    public ImageBuilder Extent(double left, double right, double bottom, double top);
    public ImageBuilder Origin(RasterOrigin origin);
    public ImageBuilder Interpolation(RasterInterpolation interpolation);
    public ImageBuilder Opacity(double opacity);
    public ImageBuilder SecondaryX();  // 行 G6a。層を ScaleX2 に載せる
    public ImageBuilder SecondaryY();  // 行 G6a。層を ScaleY2 に載せる
}
```

- **同一性**: `SpecId` は、ノードを作るときと、`with` で写すとき（record の写しのコンストラクタ）に、プロセスで一意の値を新しく振る（`Interlocked.Increment`）。record の写しのコンストラクタは値をそのまま写すので、`Id` だけを持つ基底 `SpecNode` が自分の写しのコンストラクタで振り直し、派生の record の生成された写しのコンストラクタがそれを呼ぶ（派生の型が自分のメンバーを手で写さずに済む）。仕様は不変なので、同じ `Id` のノードは中身も同じである。`Id` は record の等しさに入る（中身が同じでも、別に作ったノードは等しくない）。中身を比べるのは、コンパイルの差分（§4.8）の役目である
- **ビルダ**: `Line` は、`x` と `y` が `Create` に渡した表の列でなければ、`default` の参照なら、`y` の列が `Column<T>` でなければ（ピラミッドは `Column<T>` に作る。列の種類を見るだけでデータには触れない）`ArgumentException`。`configure` は `Line` の中で 1 回だけ呼び、`LineBuilder` の値は `LineStyle` の検査（§5.1）を通す。`Build` はレイヤーが 0 個でもよく（何も描かない）、`Build` の後のビルダは使えない（`InvalidOperationException`）。ビルダは不変の仕様を作るだけで、データに触れない
- 仕様の型を直接作ってもよい（ビルダを通さない）。そのときの検査は、コンパイル（§4.8）が同じ例外で行う
- **`IGeom` の口と不変条件 12**（PR #121 のレビュー）: `GeomFrame` の `PixelX`・`PixelY` と `GeomRanges` の `AddX`・`AddY` は、x と y の 2 成分の口である。v1 の Geom はすべて 2D で、成分の数に依らない形（span を受ける形）にすると、呼び出しのたびに span を作らせることになる。3D（§13）では、sealed class に z の成分の口（`PixelZ`・`AddZ`）を足し、今の Geom を壊さずに広げる。不変条件 12 の例外としてその文に書く。`GeomFrame` のメンバーは `Record` の中でだけ使え、外で呼ぶと `InvalidOperationException`。`Record` が受ける `RenderList` はパネルで切り抜かれていて、`Record` の中で `SetClip` や `ResetClip` を呼んでもよい。`Record` が戻った後、コンパイルがパネルの切り抜きを戻すので、後のレイヤーは崩れない
- **行 G4 の仕様**（Issue #120）: Geom ごとの sealed record と `PlotBuilder` のメソッドで、チャネルは `ColumnRef`、見た目はビルダの configure で変える（`LineLayerSpec` と同じ形）。凡例の `Label` は行 G3 の `LineLayerSpec.Label` を基底の `LayerSpec` に移したもので、`LineLayerSpec` の使い方は変わらない。塗りの色の既定は、行 G7a のパレットが入るまで黒の半透明（0, 0, 0, 128）だった。行 G7a から null で、パレットの色（§4.1 の行 G7a の色）。ビルダは、`Line` と同じく、列が `Create` に渡した表の列でない、`default` の参照、`Column<T>` が要るチャネル（ピラミッドを作る Y・YMin・YMax）が `Column<T>` でないときに `ArgumentException`。`Baseline` が有限でない、`Width` が有限で正でない、`CapWidth` が有限で 0 以上でないときは `ArgumentOutOfRangeException`（configure の線は §5.1 の `LineStyle` の検査。行 G7a から線は `StrokeSpec` で、色を除くメンバーに同じ検査）。`RuleLayerSpec` を直接作って X と Y の両方か両方とも `default` にすると、コンパイルが `ArgumentException`。`Custom` と `CustomLayerSpec` は null の `geom` に `ArgumentNullException`
- **行 G7a の色**（Issue #153）: 仕様の色は「指定していない」を null で持ち、コンパイルがテーマのパレットから決める
  - **線**: 仕様の線は `StrokeSpec` で、`LineStyle`（§5.1）と同じメンバーを持ち、色だけが `Color?` である。プロパティの名前は `Style` のまま。描画の型 `LineStyle` に「自動」の値を持たせないのは、透明や黒と区別できず、描画の型に仕様の意味が漏れるからである（`design-decisions.md`）。ビルダの書き方（`.Color()`・`.Width()`・`.Dash()`）は変わらない。`AreaBuilder.Outline` は `StrokeSpec?` を取る。`StrokeSpec` の位置引数 `Color` の型は `Nullable<Color>` で、型の名前と同じ名前のメンバー（`Color Color`）の規則は効かない。構造体の中では `Color` はプロパティを指す（`Color ?? fallback` は通る）ので、`Color` 型の静的なメンバーを中で使うときは `HyperPlot.Color` と書く。使い手の `with { Color = … }` は外なので影響しない（PR #154 で、この形と `Palette(params ReadOnlySpan<Color>)`・`Colors`・`Palettes` の静的プロパティを、Core を参照するスクラッチでコンパイルし、NativeAOT の発行でも警告 0 で動いた。0 色の `new Palette()` はコンパイルを通り、実行で `ArgumentException`）
  - **塗り**: area・band・bar・rect の `Fill` は `Color?`
  - **当て方**: i 番目の層（`PlotSpec.Layers` の位置、0 から）の系列の色は `Theme.Palette[i mod Count]`。色を指定した層も位置を数える。ある層の色を指定しても外しても、ほかの層の色は変わらない（色を指定していない層だけで数えると変わる。`design-decisions.md`）
  - **既定の見た目**: 線の Geom（line・step・rule・segment・errorbar）と、area・band の `Outline` は、色が null なら系列の色（不透明）。area と band の `Fill` が null なら系列の色をアルファ 128 で塗る（ほかの層と重なるので透かす。行 G4 の既定のアルファと同じ）。bar と rect の `Fill` が null なら系列の色を不透明で塗る
  - **独自 Geom**: `GeomFrame.SeriesColor` はその層の系列の色。凡例の見本（§4.6）も、行 G4 の黒の 1 の線の代わりに、この色の太さ 1 の線にする
  - **名前つきの色**: `Colors` は CSS Color Module Level 4 の名前つきの色の表（`css-color-4/Overview.bs` の `named-color-table`）の 148 色を、名前の Pascal case の静的プロパティで持つ（`aliceblue` は `AliceBlue`）。語の切れ目は `System.Drawing.Color` の名前に合わせる（`Cornsilk`・`Honeydew`・`SeaShell`・`PapayaWhip`・`LavenderBlush`。PR #158 のレビュー）。gray と grey の綴りの違い 7 組は両方持つ。文字列から引く口は、使い手が出るまで足さない
  - **パレット**: `Palettes` は質的なパレットだけを持つ。連続の色の写像（viridis など）は行 G7c の色のスケールと一緒にする。値の出どころ
    - `Tab10`: matplotlib の `_tab10_data`（`lib/matplotlib/_cm.py`）の 1f77b4・ff7f0e・2ca02c・d62728・9467bd・8c564b・e377c2・7f7f7f・bcbd22・17becf。matplotlib の既定の色の巡回（`matplotlibrc` の `axes.prop_cycle: cycler(color='tab10')`）で、d3-scale-chromatic の `category10` と同じ
    - `Tableau10`・`Set1`・`Set2`・`Dark2`・`Paired`: d3-scale-chromatic の `src/categorical/` の同じ名前のファイル（`Tableau10` は 4e79a7・f28e2c・e15759・76b7b2・59a14f・edc949・af7aa1・ff9da7・9c755f・bab0ab）
    - `OkabeIto`: Okabe と Ito の 8 色。原典のページ（jfly）の表は画像なので、値は R の `palette.colors()`（`src/library/grDevices/R/colorstuff.R`）から取り、R の順にする: 000000・E69F00・56B4E9・009E73・F0E442・0072B2・D55E00・CC79A7。R が足した 9 色めの灰色（999999）は入れない
- **行 G7c の色のチャネル**（Issue #168）: 列の値で色を分けるチャネル `ColorBy`・`FillBy` と、それが共有する色のスケール `PlotSpec.ScaleColor`
  - **意味**: `ColorBy` は、線の Geom（line・step・rule・segment・errorbar）では線の色、塗りの Geom（area・band・bar・rect）では塗りの色と縁（area・band の `Outline`）の色を分ける（Vega-Lite の `color` と同じ）。`FillBy` は塗りの Geom の塗りだけを分け、`ColorBy` より優先する（area の塗りを `FillBy`、縁を `ColorBy` で分けられる）
  - **カテゴリの列**（`CategoryRef.ToColumnRef()` で入れる）: 層を、カテゴリごとの系列に分ける。どの Geom でも使え、分けた系列は Geom のふだんの道（M4、画素列ごとの道、要素ごとの道）でそのまま描く（§5.5.3）。系列の色は ordinal のスケールで、カテゴリの番号 i に対して `Palette[i mod n]`。分けるのは 256 カテゴリまで（列の `CategoryCount`。使われないカテゴリも数える）で、超えたら、数と上限と`ArgumentException`（line と step の本数の多い層は、行 R3g の `Group` で扱う。`ColorBy` の上限は変えず、point とほかの Geom も例外のままにする。例外の文は、line と step では `Group` を案内し、密度は予告しない。Issue #840 の決定 1・5、Issue #499 の決定 25）。1 フレームの仕事は系列の数 × 画素で、256 カテゴリ・1,920 画素列の線で M4 の点は約 200 万（256 × 4 × 1,920）になる。線分の記録は 20 B なので 1 フレームの転送は約 39 MB、GPU は行 R4 の計測（丸の M4 の線 16 本、約 12 万の線分で約 0.68 ms、`docs/benchmarks/r4-lines.md`）から線分の数に比べて 10 ms を超える見込みである。不変条件 2（画素数と系列数で抑える）は守るが、要件 R-1 の「1 フレームの転送は数 MB 以下」は系列が少ないときの数で、256 は上限であって目標の系列数ではない。ロードマップの計測（256 カテゴリの線）の結果で、上限を下げるか、多い系列を密度の行（今は行 R3g）に送るかを決める（PR #169 のレビュー）。行 G7c の実装の計測（`docs/benchmarks/g7c-color.md`、1e8 行の混ざる線）で、1 フレームの CPU は系列 1 本あたり約 0.17 ms 増え（8 カテゴリで中央値 4.9 ms、256 で 50 ms）、要件 P-1（1 系列で p95 8 ms 以下）に収まるのは約 12 系列までだった。P-1 は 1 系列の要件なので上限は 256 のままとし、この費用を XML に書く（オーナーの決定、Issue #172）
  - **行 R3g の `Group`**（Issue #840 の決定 2・13、Issue #846）: line と step は、カテゴリの列を `Group` に取り、色を付けずに系列に分ける。系列はそれぞれ 1 本の線で、どれも層の 1 つの見た目（`Style`、なければ層の系列の色）で描く
    - **本数**: 上限を置かない。256 の上限は `ColorBy` だけのもので、同じ層で両方を使うときも `ColorBy` には掛かる。上限のある量は 2 つで、超えたら `ArgumentException` にする: カテゴリの x での系列の数（行のあるものだけ）× x のカテゴリの数（2^24、§5.5.3）と、`ColorBy` と一緒のときの 2 つのカテゴリの数の積（ヒットの系列の番号を `int` で表すため）
    - **`ColorBy` と一緒**: 色のカテゴリとグループの組のうち、行のあるものが 1 つずつ系列になり、色のカテゴリの色で描く。描く順は、色のカテゴリの番号、その中でグループの番号の順
    - **欠け**: グループの番号が −1 の行は、`ColorBy` の欠けと同じく、どの系列にも入らず、描かず、domain にも入れない。`ColorBy` と一緒のときは、どちらかが欠けた行がそうなる
    - **凡例**: グループは凡例に出さない。層の `Label` の行と線の見本は、分けない線と同じである。`ColorBy` と一緒なら、色のカテゴリの行だけを出す
    - **取らない組**: Stat の層の `Group` は `ArgumentException` にする（Stat のグループは色のカテゴリ、行 G5a）。カテゴリでない列と、`default` か別の表の列も `ArgumentException`。伸びる表（行 C4a）はカテゴリの列をまだ持てない（行 C5）ので、`Group` を書けない
    - **ツールチップ**: 層のラベル（なければ Geom の名前）の後に、線のグループの名前を括弧で出す（Issue #840 の決定 15）。`ColorBy` で分けた層も、Geom によらず、カテゴリの名前を同じ形で出す（同じ Issue の決定 18）。書き方は §6.5 の「ツールチップ」
    - **既定のホバー**: `Group` を持つ層は、半径の中のいちばん近い線 1 本だけに答える（Issue #840 の決定 16・17）。ほかの層は `X` のまま変えない。§6.5 の「`Group` を持つ層の既定」
    - 本数が多くて 1 フレームの時間が目標を超える層を密度で描く道は、行 R3g の後半で作る（Issue #840）
  - **数の列**: 行 R3e4 までは、塗りの bar と rect だけが取り、要素ごとに sequential か diverging の色を付ける。要素ごとの色は画素列ごとにまとめられない（まとめた棒の色が決まらない）ので、数の x の bar は見える棒の数、rect は要素の総数が 131,072 以下なら要素ごとに描き、超えたら要素の数と上限を書いた `InvalidOperationException`（rect と segment の上限と同じ数、§5.5.3）。カテゴリの x の bar（行 G7b）では、行の総数が 131,072 以下なら行ごとの棒を番号の順に重ねて描き、超えたらコンパイルで同じ例外にする。行 R3e3 から、この 3 つの例外は cartesian ではなくなる（polar のパネルでは例外のまま、§5.5.3）。数の色の bar は棒を矩形として、要素が 131,072 を超える層を segment と rect の大きなデータの道（§5.5.3 の「行 R3e3 の大きなデータの道」）で描く。数の x の棒は層の要素の数で道が決まるので、見える棒を数えて投げるフレームの中の例外もなくなる（Issue #504 の決定 4・7）。M4 の線の Geom（line・step・area・band）は数の列を取らない（`ArgumentException`）。M4 は画素列ごとに点を選ぶので、線に沿った色の値が決まらない
  - **線分ごとの色**（行 R3e4、Issue #504 の決定 8）: rule・segment・errorbar は、行 R3e4 から数の列の `ColorBy` を取る（それまでは `ArgumentException`）。線の記録は折れ線ごとに 1 回の描画（§5.3 の 3 つの段）で色も 1 つなので、要素ごとの色を要素ごとの折れ線にすると、131,072 本で約 39 万回の描画になる。そこで、数の色の層は NaN で区切った折れ線にせず、見える要素の記録を層に 1 回の描画で描く（Issue #168 のオーナーの決定で線の描き方に線分ごとの色を足すとし、形を Issue #799 の決定 1 で決めた。§5.3 の「線分ごとの色」）。rule と errorbar は、見える要素が 4W を超えても画素列ごとにまとめず（まとめた線の色が決まらない）、見える要素が 131,072 まで要素ごとに描く。segment は要素の総数 131,072 の今の上限のままである。行 R3e5 から、131,072 以下でも、塗る画素と記録の時間が 1 フレームを超える層は密度で描き、polar のパネルでは要素を間引く（§5.5.3）。カテゴリの x の rule と errorbar（行 G7b）は、数の色のカテゴリの x の bar と同じく、カテゴリの極値の線でなく行ごとの線を番号の順に重ねて描き、行の総数をコンパイルで 131,072 に抑える（Issue #810 の決定 4）。要素が 131,072 を超える層は、行 R3e3 の大きなデータの道（§5.5.3）で描く（行 R3e3 までは `InvalidOperationException` だった）。polar のパネルでも描く。rule と errorbar の部品は放射線か円の弧で、記録に角度と半径を持たせて距離を式で求め、らせんになる segment は両端の角度と半径を送ってシェーダが弦を作る（Issue #810 の決定 3・8・15、§5.3 の「線分ごとの色」）。errorbar は 1 要素（縦線と端の横線 2 本）に 1 色である。色の値が NaN の要素は描かず、ヒットテスト（§6.3）にも答えない
    - **重なり**（Issue #799 の決定 1・2）: 色の違う要素が重なる画素の色は、要素を 1 つずつ記録の順（行の順。rule と errorbar では位置の順でもある）に重ねた色になる。errorbar の縦線と端の線の継ぎ目は、1 つの要素の中なので 1 回だけ塗る。数の色の層では、半透明の要素が重なると、色が同じでも重なった所が濃くなる（要素を 1 つずつ重ねる定義のとおり）。定数の色の層は今のまま、層の線を 1 つの形として 1 回だけ塗る（§5.5.3 の「線のまとめ方」）ので、重なっても濃くならない
  - **定数の色との関係**: 同じ層で、定数の色と、同じものを分けるチャネルの両方を与えたら `ArgumentException`（線の Geom の `Style.Color` と `ColorBy`、塗りの Geom の `Fill` と `FillBy`、`Fill` と `ColorBy`（`FillBy` がないとき）、area・band の `Outline` の色と `ColorBy`）。`FillBy` を線の Geom に与えたら `ArgumentException`
  - **両方を与えた area と band**: 塗りは `FillBy` の列で、縁（`Outline`）は `ColorBy` の列で、それぞれ別に分ける。塗りと縁はもともと別に記録するので（§5.5.3）、組み合わせの系列は作らない
  - **層の数え方**: 行 G7a の系列の色は層の位置で数える。分けた層も位置は 1 つで、ある層を分けても外しても、ほかの層の色は変わらない
  - **欠け**: カテゴリの番号が −1 の行はどの系列にも入らず、描かない。数の色の列が NaN の要素も描かない（matplotlib の「bad」の既定の透明、Vega-Lite の null の行を外す形と同じ）
  - **列の長さ**: 色の列は、層の要素の列（X、rect は XMin）と同じ表の、同じ長さの列で、違えば `ArgumentException`
  - **独自 Geom**: `CustomLayerSpec` に `ColorBy`・`FillBy` を与えたら `ArgumentException`。`IGeom` は自分で列を読み、系列に分ける口を持たない。`GeomFrame` から色のスケールを引く口は、使い手が出てから足す
  - **重なり**: 分けた bar と area は、同じ x の棒や塗りが重なり、カテゴリの番号の順に描く（ggplot2 の `position = "identity"`）。行 G5a から、分けた bar と area の既定は積み上げで、この重ね描きは `Position.Identity` を与えたときになる（下の「行 G5a の Position」）
  - **ビルダ**: `LineBuilder.ColorBy(CategoryRef)`、`AreaBuilder.ColorBy`・`FillBy(CategoryRef)`、`FillBuilder.ColorBy(CategoryRef)` と `ColorBy<T>(ColumnRef<T>)`。列が `Create` に渡した表の列でない、`default` の参照なら `ArgumentException`（ほかのチャネルと同じ）。area のビルダに数の列の口を作らないのは、取らないものを型で書けるからである。`LineBuilder` は、数の列を取る rule・segment・errorbar と、取らない line・step・Stat の層（密度、移動平均、要約の範囲）が同じ型を使うので、行 R3e6 で `ColorBy<T>(ColumnRef<T>)` を持ち、取らない層はコンパイルが `ArgumentException` で断る（Issue #810 の決定 18。`LineBuilder.Position` を line にも置けるのと同じ）
  - **色の写像の値**（Grill の決定）: 12 の写像はすべて matplotlib から取る。viridis・plasma・inferno・magma・cividis は `lib/matplotlib/_cm_listed.py` の `_viridis_data` などの 256 色の表（0〜1 の実数）をそのまま 256 段にする。Blues・Greens・Oranges・Reds・RdBu・BrBG・PuOr は `lib/matplotlib/_cm.py` の `_Blues_data` などの色の並び（9 色か 11 色）を、`LinearSegmentedColormap.from_list` と同じく 0〜1 に等間隔に置いて 256 段（`image.lut` の既定 256、`lib/matplotlib/cm.py`）に線形に補間する。バイトへは matplotlib の `bytes=True` と同じく ⌊v · 255⌋（`colors.py` の `(lut * 255).astype(np.uint8)`）。値 t から位置へは `Colormap.__call__` と同じく ⌊t · 256⌋ で、t = 1 は 255、範囲の外は端の色、NaN は透明（`colors.py` の `_get_rgba_and_mask`）。d3-scale-chromatic の ColorBrewer の写像は B スプラインで補間するので値が違い、使わない（`design-decisions.md`）。`ColorMap` のコンストラクタも、与えた色を同じ形で 256 段にする。コードの中では、viridis など 5 つの数を 10^6 倍した `int` の表（matplotlib は小数 6 桁で書くので、n / 10^6 が解析と同じ double になる）、ColorBrewer の数を書かれたままの `double` の表で持つ。文字列で持って起動のときに解析すると、NativeAOT の実行ファイルが約 70 KB 大きくなった（行 G7c の実装、`docs/benchmarks/g7c-color.md`）。表は CPU の色の写しに使い、行 R3b1 の密度タイル（画像と同じ `DrawImage` で描く、§5.5.2）が同じ表を 256 × 1 のテクスチャにする（§4.2）
  - **スクラッチのコンパイル**: この形（3 つのスケールの型と `Scale` の 3 つの口、`ColorMap(params ReadOnlySpan<Color>)`、`LayerSpec.ColorBy`・`FillBy`、`PlotSpec.ScaleColor`、ビルダの口、§4.9 の例）を Core の中のスクラッチと、それを使うスクラッチの実行ファイルでコンパイルし、NativeAOT の発行でも警告 0 だった。`OrdinalScaleSpec` は、汎用の `WithTitle<T>` の制約（`ContinuousScaleSpec`）を満たさないので、band と同じく専用の多重定義が要る（CS0311）。`UniformColumn` は破棄する型でない（`using` は CS1674）
- **行 G8 の text**（Issue #184）: データの行ごとに、文字列のラベルを 1 つ置く Geom（要件 G-3）
  - **ラベルの元**: `Text` は、カテゴリの列（`CategoryRef.ToColumnRef()`）ならカテゴリの名前、数の列（`Column<T>` か `UniformColumn`）なら値を `Format` で書いた文字列である。文字列の列の型は作らない。行ごとに違う文字列が無数にありうる列は、整形のキャッシュ（§5.6）に収まらず、描くたびに整形して確保する。カテゴリの列なら文字列の種類はカテゴリの数で抑えられ、名前の文字列は列が持つ（`design-decisions.md`）。数の列の値は、整数の列（`long`・`int`・`byte` の `Column<T>` と整数の `UniformColumn`）も `double` にして書く。2^53 を超える `long` は丸まり、`long` の日時も数として書かれる（日時の書式は軸の time のスケールだけで、§4.6）
  - **書式**: `Format` は軸の `TickFormat` と同じ `TickFormatter` で、契約も同じ（64 文字の作業領域に書かせ、偽を返すか `charsWritten` が 0 から 64 の外なら、層の番号と値を書いた `InvalidOperationException`。デリゲートの例外は `Render` からそのまま出る。§4.6 の「利用者の書式」）。null なら `double` の `"G6"`（有効数字 6 桁、インバリアントカルチャ）。0 文字は空のラベルで、描かない。カテゴリの列に `Format` を与えたら `ArgumentException`。`Format` が変わったかは、デリゲートの参照の等しさで決める。同じ書式は同じデリゲート（`static` のラムダかメソッドグループ）で渡す。仕様を毎フレーム作り直すホストが、毎フレーム新しいデリゲートを渡すと、毎フレーム全行の文字列を書き直して確保する（XML に書く）
  - **位置**: x が数の列なら x のスケールで、カテゴリの列なら band の真ん中（`BandX(i) + BandWidth / 2` と同じ点、§4.2）に置く。y は数の列だけで、カテゴリの y は取らない（行 G7b と同じ）。並びは求めない（segment・rect と同じ）
  - **見た目**: `Color` が null なら系列の色（行 G7a）を不透明で。`Size` は DIP で、`HeadlessRenderer` の `Scale` を掛けて記録する。書体とロケールはテーマの `FontFamily` と `Locale`（§4.7）、太さは `Normal`。`Horizontal` と `Vertical` は、ラベルの箱のどの点を基準点に当てるか（既定は箱の真ん中）、`OffsetX` と `OffsetY` は基準点から画面の向きにずらす量（右と上が正）、`Rotation` は箱を回す（`TextStyle` と同じ 3 通り）
  - **色を分ける**: `ColorBy` はカテゴリの列だけを取り、層を行 G7c の分けた層（§5.5.3 の「カテゴリで分けた系列」の区間の道と集める道）に乗せ、カテゴリごとの系列を text のふだんの道で、その系列の色（ordinal、§4.2）で描く。新しい道は作らず、凡例も行 G7c の分けた層と同じ（カテゴリの行を出し、見本は text の「a」）。集める列は 4,096 行以下なので小さい（PR #185 のレビュー）。数の列の `ColorBy` と、`FillBy` は `ArgumentException`。`Color` と `ColorBy` の両方も `ArgumentException`（行 G7c の「定数の色との関係」と同じ）
  - **ビルダ**: `PlotBuilder.Text` の 4 つの多重定義（x とラベルのそれぞれが数の列かカテゴリの列）と `TextBuilder`。列が `Create` に渡した表の列でない、`default` の参照なら `ArgumentException`。`Size` が有限で 0 より大きく 512 以下でない、`Offset` が有限でない、`TextAlign`・`TextBaseline`・`TextRotation` の定義にない値なら `ArgumentOutOfRangeException`。ラベルがカテゴリの列の `Text` で、configure が `Format` を与えたら `ArgumentException`。仕様を直接作ったときは、コンパイルが同じ例外で確かめる。`Size` に倍率 s を掛けて 512 を超えたら、コンパイルが学習の前に、層の番号と値を書いた `ArgumentException` を投げる（テーマの文字の大きさの検査と同じ形、§4.7。記録の途中で `DrawText` が投げる形にしない）
  - **列の長さ**: X・Y・`Text`（と `ColorBy`）は同じ表の列で、表の列はどれも同じ長さである（`DataTableBuilder.Build` が確かめる、§3.1）。そのため text の層は長さを確かめない（行 G8 の実装。設計は「違えば `ArgumentException`」としていたが、その場合は作れない）
  - **スクラッチのコンパイル**: この形（`TextLayerSpec`、`PlotBuilder.Text` の 4 つ、`TextBuilder`、§4.9 の例）を Core を参照するスクラッチでコンパイルした（下の §4.9）
- **行 G9 の image**（Issue #196）: ラスタ（§3.7）を矩形に置く Geom（要件 G-3）
  - **持ち方**: `ImageLayerSpec` は `Raster` を直接持つ。表の列はどれも同じ長さで、ラスタの要素の数（幅 × 高さ）とは合わないからである。`PlotSpec.Data` はほかの層のための表のままで、image だけのプロットでも要る（空の表でよい）
  - **置く所と向き**: `Extent` はデータの単位で、画像の左・右・下・上の辺の座標である。`Origin` が `Upper` なら行 0 を上の辺に、`Lower` なら下の辺に置く。列 0 はいつも左の辺である。既定の `Extent` は (−0.5, 幅 − 0.5, −0.5, 高さ − 0.5) で、画素 (列 c、行 r) の中心は x = c、y は `Upper` なら 高さ − 1 − r、`Lower` なら r にある。画像の向きは画面で決まり、層は y のスケールを逆にしない（Issue #196 のオーナーの決定。matplotlib の `imshow` は既定の extent (−0.5, 幅 − 0.5, 高さ − 0.5, −0.5) で y 軸を逆にして行 0 を上に出すが、HyperPlot の層はスケールを変えない、`design-decisions.md`）。y の目盛りで行の番号を読みたいときは、`Lower` と y の `Reverse` を使う。`Left` > `Right` や `Bottom` > `Top` の `Extent` は、画像を左右や上下に裏返す
  - **値**: 数のラスタは、プロットの色のスケール（`PlotSpec.ScaleColor`、sequential か diverging、行 G7c）で塗る。`ScaleColor` が null なら、ほかの数の色の層と同じく sequential（viridis、linear）。ordinal のスケールと数のラスタの組は `ArgumentException`。RGBA の画像は色のスケールを使わない
  - **読み方**: テクセルが画素より大きいとき（拡大）は `Interpolation`（既定は `Nearest`、`Bilinear` も選べる）。縮小はミップマップの段（§3.7）が平均を受け持つ。matplotlib の既定の Hanning の補間（`lib/matplotlib/image.py` の `_resample`）は作らない
  - **`Opacity`**: 画像全体に掛けるアルファ（0〜1）。NaN の画素は `Opacity` によらず透明
  - **座標系**: flip は受ける（画像の x の向きが縦になる）。polar は、層の番号を書いた `ArgumentException`（極座標へ曲げて描くには画素ごとの逆写像が要る。`design-decisions.md`）
  - **色のチャネル**: `ColorBy` と `FillBy` は `ArgumentException`。`Label` は持てるが、凡例の層の行は出さない（数のラスタの色はカラーバーで読む、§4.6）
  - **ビルダ**: `PlotBuilder.Image` と `ImageBuilder`。`raster` が null なら `ArgumentNullException`。`Extent` の値が有限でない、`Right − Left` か `Top − Bottom` が有限でない（§4.8 の「範囲の幅」）、`Left` と `Right` か `Bottom` と `Top` が等しいとき、`Opacity` が 0〜1 の外か NaN、`RasterOrigin`・`RasterInterpolation` の定義にない値なら `ArgumentOutOfRangeException`。仕様を直接作ったときは、コンパイルが同じ例外で確かめる
  - **スクラッチのコンパイル**: この形（`Raster`・`Raster<T>`、`ImageLayerSpec`、`PlotBuilder.Image`、`ImageBuilder`、§4.9 の例）を Core を参照するスクラッチでコンパイルした（§4.9）
- **行 G5a の Position**（Issue #204）: 層の中の要素を、グループごとに積むか並べる（要件 G-5）
  - **グループ**: 層の `FillBy`（塗りの Geom）か `ColorBy` のカテゴリで、行 G7c の分けた層の系列がそのままグループである。Position のグループに `Group` のチャネルは使わない（行 R3g の `Group` は、Position を取らない line と step だけのものである。ggplot2 は離散のチャネルの組み合わせでグループを作る、`R/grouping.R`）。分けない層はグループが 1 つ。積み上げと並べは層の中だけで、層をまたがない（ggplot2 の Position と同じ）。層をまたぎたいときは、1 つの層にまとめて色のカテゴリで分ける
  - **既定**（`Position` が null）: カテゴリで分けた bar と area は `Stack`、ほかは `Identity`。ggplot2 の `geom_bar`・`geom_col`・`geom_area` の既定は stack（`R/geom-bar.R`・`R/geom-ribbon.R`）、Vega-Lite は bar・area・arc を既定で積む（`src/stack.ts` の `STACK_BY_DEFAULT_MARKS`）。行 G7c の重ね描きは `Position.Identity` で選べる。分けない層の既定は identity のままで、行 G7b のカテゴリの x の bar（カテゴリごとの最大と最小の棒）は変わらない。Vega-Lite は色のない bar も行ごとに積む（`stack` は色を求めない）が、行 G7b の棒の意味を変えないため、分けない層は `Stack` を与えたときだけ積む
  - **Geom**: `Stack` と `Fill` は bar と area、`Dodge` は bar・errorbar・縦の rule が取る。Geom が取らない種類の Position を与えたら、層の番号と Geom と Position の種類を書いた `ArgumentException`。area の `Dodge`、errorbar と縦の rule の `Stack`・`Fill`、ほかの Geom（line・step・band・rect・横の rule・segment・text・image・独自 Geom）の `Identity` でない Position がこれに当たる。errorbar を積まないのは、根元に付かない範囲を積む意味が定まらないからである（ggplot2 は「Stacking not well defined when not anchored on the axis」と警告して ymax で積む、`R/position-stack.R`）。連続の色（数の `ColorBy`）の bar に `Stack`・`Fill` を与えたら `ArgumentException`（要素ごとの色を、行の和の段の 1 つの色にできない）。連続の色の bar の `Dodge` はグループが 1 つで、identity と同じに描く
  - **stack**: 同じ x のグループの値を積む。同じ x と同じグループに行が何本もあれば、その行の和を積む。ggplot2 は行を 1 本ずつ `cumsum` で積み（`pos_stack`）、Vega-Lite も行ごとに積む（vega の `packages/vega-encode/src/Stack.js`）ので、グループの段の高さは行の和で、同じ形になる
    - **正と負**: 正の値と負の値は別に積み、正は 0 から上へ、負は 0 から下へ積む（ggplot2 と、Vega-Lite の既定の `zero` と同じ）
    - **順**: カテゴリの番号の最後のものを 0 の隣に、最初のものを一番外に置く。ggplot2 は `order(xmin, -group)` で積むので group 1 が一番上（`R/position-collide.R`）、Vega-Lite は y の積み上げを降順に並べるので最初のカテゴリが一番上である（`src/compile/data/stack.ts`）。凡例の上からの並び（§4.6）と同じになる
    - **欠け**: NaN の値と、番号 −1 の行（x か色のカテゴリ）は足さない（ggplot2 は NA を 0 として積む）
    - **根元**: 積んだ層は 0 から積む。bar と area の `Baseline` が 0 でなければ `ArgumentException`（ggplot2 と Vega-Lite の積み上げにも根元の値はない）
    - **x のそろえ方**: カテゴリの x はカテゴリごとに積む。数の x の bar は x の値が正確に等しい行どうしを積む（ggplot2 は `xmin` ごと、Vega-Lite は x の値でまとめる）。数の x の area は、ggplot2 の `stat_align`（`R/stat-align.R`）と同じく、系列ごとに線形に補間した値を x の和集合の上で積む（§5.5.3）
  - **fill**: 積んだ後、x ごとに、正の段を正の和で、負の段を負の和の絶対値で割る（正は 0〜1、負は −1〜0）。和が 0 の x は 0 のまま（ggplot2 の `position_fill`、`R/position-stack.R`）。vega の normalize は負の値を絶対値にして上へ積み、和が 0 の x で NaN を出す（`Stack.js`）ので取らない
  - **dodge**: band の幅をグループの数 nk（色のカテゴリの列の `CategoryCount`）で等分した場所に、グループを番号の順に左から置く（`Reverse` の band でも番号の順に左から）。値のない x でも、そのグループの場所は空ける（ggplot2 の `preserve = "single"`、Vega-Lite の `xOffset` の入れ子の band と同じ。ggplot2 の既定の `"total"` は x ごとにあるグループの数で等分し直すので、セルが空かを数える仕事が要る、`R/position-dodge.R`）。各場所の中で `Padding` の割合を空け、要素を場所の真ん中に置く。既定の 0 は、ggplot2 の `position_dodge` と、Vega-Lite の offset の band（`offsetBandPaddingInner` に既定がなく vega の 0）と同じ
    - **数の x の bar**: `Width`（既定は §5.5.3）を nk で等分し、系列 s の棒を x + Width · ((s + 0.5) / nk − 0.5) を真ん中に、幅 Width / nk · (1 − `Padding`) で描く（ggplot2 の `position_dodge` の式 `x + width * ((idx - 0.5) / n - 0.5)` と同じ）
    - **errorbar と縦の rule**: band の x だけで、数の x の errorbar と縦の rule に `Dodge` を与えたら `ArgumentException`。ずらす幅をデータの単位で決めるものがない（ggplot2 は `position_dodge(width = …)` で与えさせる）。errorbar の端の幅は `CapWidth` のまま（場所の幅に合わせない）
  - **ビルダ**: `FillBuilder`・`AreaBuilder`・`LineBuilder` の `Position(PositionSpec)`。null は `ArgumentNullException`。Geom との組は、ビルダからは決まらない（`LineBuilder` は line にも使う）ので、コンパイルが確かめる。`Position.Dodge` の `padding` が 0 以上 1 未満でなければ `ArgumentOutOfRangeException`、`with` で範囲の外の `Padding` を入れた仕様は、コンパイルが `ArgumentException`。`Position.Identity`・`Stack`・`Fill` は 1 つの値を使い回す（不変なので共有してよい）。`PlotBuilder.ErrorBar(CategoryRef, …)` と `VRule(CategoryRef, …)` はカテゴリの x の口で、列の検査は `Bar(CategoryRef, …)` と同じ
  - **カテゴリの x の errorbar と縦の rule**（行 G7b から）: errorbar はカテゴリごとに 1 本で、YMin の最小から YMax の最大までの線と端を、band の真ん中（dodge なら場所の真ん中）に引く。縦の rule は、行のあるカテゴリ（分けた層では、そのグループの行があるセル）の band の真ん中に、パネルの高さいっぱいの線を引く。描き方は §5.5.3
  - **名前**: 静的クラス `Position` と、`LayerSpec.Position` とビルダの `Position` メソッドは同じ名前である。利用者のコードの `b.Position(Position.Stack)` は、メンバーの呼び出しと型の名前に分かれて通る。ライブラリの中で、`LayerSpec` とビルダの型の中から静的クラスを使うときは `HyperPlot.Position` と書く（`PlotSpec.Coord` と静的クラス `Coord` と同じ）
  - **スクラッチのコンパイル**: この形（`PositionSpec` と 4 つの派生、`Position`、`LayerSpec.Position`、3 つのビルダの `Position`、`PlotBuilder.ErrorBar(CategoryRef, …)`・`VRule(CategoryRef, …)`、`with` で `Padding` を変える写し）を Core の中のスクラッチと、それを使うスクラッチの実行ファイルでコンパイルし、NativeAOT の発行でも警告 0 で動いた。`private protected` のコンストラクタの summary は StyleCop の SA1642 の決まった文で始める
- **行 G5b の Stat**（Issue #214）: 層の列から、描く値の表を作る（要件 G-4）。Stat の結果は、ワーカーが列の版ごとにデータ全体から作る派生の表で、層はその表の上で、Geom のふだんの道と Position（行 G5a）で描く（§4.3・§5.5.3）。ggplot2 と同じく、Stat を層に置き（`geom_bar(stat = "count")`、`geom_histogram` は bar と bin、`R/stat-.R`）、Vega-Lite のようにチャネルの `bin` と `aggregate` には書かない（`design-decisions.md`）
  - **y**: Stat を持つ層は、y を Stat の出力から取る。bin と count の層は `Y` を持たない（`default`。与えたら `ArgumentException`）。summary の層は、まとめる値の列を `Y`（bar）か `YMin`（errorbar。`YMax` は `default` か `YMin` と同じ列）に持つ。そのため step・area・bar の `Y` は、行 G5b から `required` でない。Stat のない層で `Y` が `default` なら、コンパイルが層の番号を書いた `ArgumentException`
  - **Geom**: bin は bar・area・step、count はカテゴリの x の bar、summary はカテゴリの x の bar（`Value` の 1 つの値）と errorbar（`Low` から `High`）が取る。ほかの組（数の x の count・summary、カテゴリの x の bin、line・band・rect・rule・segment・text・image・独自 Geom の Stat）は、層の番号と Geom と Stat の種類を書いた `ArgumentException`。Stat を持つ層の `ColorBy`・`FillBy` はカテゴリの列に限り、数の列（要素ごとの連続の色、行 G7c）なら層の番号を書いた `ArgumentException`（Stat の出力には行ごとの値がなく、数の色の列で塗れない）。ggplot2 の `stat_count` は数の x でも値ごとに数える（`R/stat-count.R`）が、1e9 行では値の種類に上限がないので取らない。ggplot2 の `stat_summary` の既定の Geom は pointrange（`R/stat-summary.R`）だが、点の Geom は行 R3a で作り、pointrange は v1 で作らず、要件 G-14 の行 G12 で足す（要件 G-3 の Geom にないため。Issue #504 の決定 2）
  - **グループと Position**: Stat は層の色のグループ（`ColorBy` か `FillBy` のカテゴリ、行 G5a）ごとに計算し、その後で Position を当てる。ggplot2 も、グループごとに Stat を計算してから Position を当てる（`R/plot-build.R` の `compute_statistic` の後の `compute_position`）。そのため、色で分けたヒストグラムは既定で積み上がる
  - **bin の区切り**: Vega の刻み（`vega-statistics/src/bin.js`）で選ぶ。範囲の幅 span から level = ⌈log₁₀ `MaxBins`⌉、刻み = 10^(round(log₁₀ span) − level) とし、⌈span / 刻み⌉ が `MaxBins` を超える間は 10 倍する。次に、刻みを 5 で割って区切りの数が `MaxBins` 以下に収まればそれを取り、続けてその刻みを 2 で割って収まればそれを取る（`divide` [5, 2] を順に試す）。端は刻みの倍数に丸める（下端は ⌊min / 刻み⌋ · 刻み、上端は ⌈max / 刻み⌉ · 刻み）。`Step` を与えたらそれを刻みに、`Anchor` を与えたら端がその値を通るようにずらす。Vega-Lite の既定 `maxbins` 10 と `nice` と同じで、端が軸の目盛りと同じきりのよい数になる。ggplot2 の既定 30 個（範囲から決め、使うよう促す表示を出す、`R/bin.R` の `fix_bin_params`）と、numpy・matplotlib の 10 個（範囲の端そのもの）は取らない（`design-decisions.md`）
  - **区間**: [a, b) とし、最後の区間だけ [a, b]（最大の値は最後の区間に入る）。numpy（`histogram` の「The last bin includes the right edge」）、matplotlib、Vega（最大の値を最後の区間に寄せる、`Bin.js`）と同じ。ggplot2 は (a, b]（`closed = "right"`）
  - **数えない値**: NaN と ±∞ は数えない（ggplot2 は数えずに警告する、`R/stat-.R` の `remove_missing`）。番号 −1 の色のカテゴリの行も数えない
  - **区切りの範囲**: 層の x の、有限の値の最小と最大（スケールの空間）。区間のパネル（行 G6b）では、列の全体でなく区間の範囲（§5.5.3 の「学習」）を使う。列の統計（§3.2）の端が有限ならそれを使い、±∞ を含むなら、ワーカーが 1 度なめて有限の値の最小と最大を求める（数えない値と同じ扱い。行 G4 の学習は無限大の端で投げるが、bin は数えない値を除いて区切る）。有限の値がなければ区切りも矩形もない。幅 span は Vega と同じく (max − min) が 0 なら |min|、それも 0 なら 1（`bin.js`）。`Step` を与えたら、区切りの数は ⌈span / `Step`⌉（`Anchor` でずれる分を含む）で、10,000 を超えたら、数と上限を書いた `ArgumentException`（`MaxBins` の上限と同じ数。§4.8 の検査）
  - **区切りの共有**: 区切りは、層の x 全体の範囲（列の統計）で 1 つにし、色のグループに共有する。ggplot2 もパネルの範囲で区切る（`R/bin.R` の `compute_bins`）ので、積み上げた棒の位置がそろう
  - **y の値**: `Output` が `Count` なら区切りの度数、`Density` なら度数 / (n · 幅)（n はそのグループの数えた値の数、幅は x のスケールの空間の幅。log の x なら log の単位、time の x ならスケールの単位）。区切りをスケールの空間で選ぶので、幅もその空間で測り、軸の上で棒の面積が密度に比例する（区切りの面積の和が 1）。ggplot2 は変換の後の値で区切って `count / width / sum(count)` を出す（`R/bin.R` の `bin_out`）ので同じ値で、numpy の `density=True` とは、linear の x（log の x なら log の値を渡したとき）で同じ値になる（PR #215 のレビューでオーナーが決定）。ggplot2 の `ncount`・`ndensity` は作らない
  - **スケールの空間**: 区切りは x のスケールの空間で選ぶ（log の x では log の値で等間隔。ggplot2 も変換した後の値で区切る）。time の x では、刻みを行 G3 の日時の目盛りの段（§4.6）から、区切りの数が `MaxBins` 以下に収まる最も細かい段で選び、端は暦の境（月・年は長さが違うので、区切りの幅もそろわない）。`Step` を time の x に与えたら、time のスケールの単位の幅として使う
  - **count**: カテゴリの x のカテゴリごと（色で分けたらセルごと）に行を数える。x の番号 −1 の行は数えない
  - **summary**: カテゴリの x のセルごとに、`SummaryOp` で値をまとめる。NaN の値は数えない。値のないセルは描かない
    - `Mean`・`Min`・`Max`: 平均・最小・最大
    - `Quantile(p)`: 厳密な type 7（Hyndman と Fan）。値を小さい順に並べた n 個の x₍₁₎…x₍ₙ₎ で、h = (n − 1) p、x₍⌊h⌋+1₎ + (h − ⌊h⌋)(x₍⌊h⌋+2₎ − x₍⌊h⌋+1₎)。numpy の既定の `linear`、R の既定、d3、Vega（`vega-statistics/src/quantiles.js`）と同じ値になる。近似（t-digest、KLL、Spark の Greenwald-Khanna）は取らない（`design-decisions.md`）
    - `Custom(IStat)`: 利用者の Stat（下の「`IStat`」）
    - ggplot2 の既定の `mean_se`（平均 ± 標準誤差、`R/stat-summary.R`）は、標準偏差が要件 G-4 にないので作らない。`IStat` で書ける
  - **`IStat`**（要件 N-6）: セルの状態（`StateLength` 個の double、0 で始まる）に、そのセルの値（NaN を除く）の一続きを `Fold` で畳み、ワーカーの部分の状態を `Merge` で合わせ、`Result` でセルの値にする。呼び方の契約: (1) `Fold` は 1 つのセルについて何度でも、どんな長さの span（長さ 1 を含む）でも呼ばれうる。呼ぶ回数と span の長さに意味を持たせない（ワーカーはチャンクの行をセルごとに仕分けた一続きで呼ぶが、その切れ目は約束しない）。(2) `Merge` は 2 つの状態を合わせる結合的な操作で、0 の状態と合わせても変わらない。(3) `Result` はセルごとに 1 回で、値が 1 つもないセル（状態が 0 のまま）には呼ばない。XML にも書く。和や積率のように、部分から合わせられる量を書ける。quantile のような、全部の値が要る量は書けない。合わせる順は、チャンクを決まった数の組に分け、組ごとにチャンクの順に畳んでから、組の順に合わせる（行 G5a のセルの和と同じ。ワーカーの数で結果が変わらない）。`Fold`・`Merge`・`Result` はワーカーのスレッドから呼ぶので、`IStat` の実装は自分の状態だけを読み書きする（XML に書く）。投げた例外は、ワーカーの仕事の失敗として `Render` から出る（§4.8）。§4.3 の「チャンク単位のデリゲート」はこの形で作る
  - **ビルダ**: `PlotBuilder.Histogram`（bar と `Stat.Bin`）、`Count`（カテゴリの x の bar と `Stat.Count`）、`Summary`（カテゴリの x の bar と `Stat.Summary(value)`）、`SummaryRange`（カテゴリの x の errorbar と `Stat.Summary(low, high)`）。area と step の bin は、仕様の型（`new AreaLayerSpec { X = …, Stat = Stat.Bin() }`）で作る（`PlotBuilder.Area` は y の列を取るので）。`Stat.Bin` の引数（`maxBins` が 1 から 10,000 の外、`step` が有限で正でない、`anchor` が有限でない、`Output` が定義にない）は `ArgumentOutOfRangeException`。`with` で範囲の外を入れた仕様はコンパイルが `ArgumentException`
  - **名前**: 静的クラス `Stat` と `LayerSpec.Stat` は同じ名前で、`Position`（行 G5a）と同じ扱い（ライブラリの中では `HyperPlot.Stat` と書く）
  - **スクラッチのコンパイル**: この形（`StatSpec` と 3 つの派生、`BinOutput`、`SummaryOp`・`SummaryKind`、`IStat` を実装した型、`Stat`、`LayerSpec.Stat`、`required` を外した step・area・bar の `Y`、`PlotBuilder` の 4 つの口と省略した引数、`with` で `MaxBins` を変える写し）を Core の中のスクラッチと、それを使うスクラッチの実行ファイルでコンパイルし、NativeAOT の発行と実行で警告 0 だった。`Stat.Summary()` は 1 つめの多重定義に決まる
- **行 G5c の Stat**（Issue #222）: 行 G5b の枠の上に、density（KDE、1D）・smooth（移動平均）・bin（2D）を足し、要件 G-4 の Stat をそろえる。派生の表、群（`ColorBy` か `FillBy` のカテゴリ）ごとの計算とその後の Position、x のスケールの空間で計算すること、数えない値（NaN・±∞・番号 −1 の群）は行 G5b と同じ
  - **Geom**: density は line と area、smooth は line、bin 2D は rect が取る。行 G5b の「ほかの組」の `ArgumentException` から、line の density と smooth、rect の bin 2D を外す。ほかの組（bar・step の density と smooth、area の smooth、rect でない bin 2D、カテゴリの x のこの 3 つ）は行 G5b と同じ `ArgumentException`。Stat を持つ層の X（bin 2D は `XMin` と `YMin`）は並びを問わない（行 G5b の bin と同じく、並んだ値は派生の表が持つ）
  - **y**: density の層は `Y` を持たない（`default`。与えたら `ArgumentException`）。そのため line の `Y` は行 G5c から `required` でなく、Stat のない line の `default` の `Y` は、行 G5b の step・area・bar と同じくコンパイルが層の番号を書いた `ArgumentException`。smooth の層は、平均する値の列を `Y` に持つ
  - **bin 2D のチャネル**: x の列を `XMin`、y の列を `YMin` に持ち、`XMax`・`YMax` は `default` か同じ列（行 G5b の summary の errorbar が値の列を `YMin` に持つのと同じ扱いで、新しいチャネルを足さない。オーナーが決定）。そのため rect の 4 つのチャネルは行 G5c から `required` でなく、Stat のない rect の `default` のチャネルはコンパイルが `ArgumentException`。セルは数（か密度）で塗るので、層の `Fill`・`ColorBy`・`FillBy` は null、`Position` は null か `Identity` に限る（違えば `ArgumentException`）
  - **density の計算**: R の `density.default`（`src/library/stats/R/density.R`。ggplot2 の `stat_density` が `R/stat-density.R` で `stats::density(x, bw = "nrd0", kernel = "gaussian", n = 512, from = range[1], to = range[2])` と呼ぶ）の手順を移す。群 k の有限の値 n_k 個（スケールの空間）と帯域幅 h_k から:
    1. 格子の点の数 m = max(`Points`, 512) で、512 を超えたら 2 の冪に上げる（R の `n <- max(n, 512)` と `2^ceiling(log2(n))`）。格子は lo = from − 4 h_k から up = to + 4 h_k までの m 点で、間隔 δ = (up − lo) / (m − 1)（R の `ext = 4`）。[from, to] は下の「範囲」
    2. 線形の配り（R の `BinDist`、`src/library/stats/src/massdist.c`）: 値 v ごとに p = (v − lo) / δ、i = ⌊p⌋、f = p − i として、i ≤ m − 2 なら格子 i に 1 − f、i + 1 に f を足し、i = m − 1 なら格子 m − 1 に 1 − f を足す（R の右の端と同じ）。値は [from, to] にあり lo は from より下なので p ≥ 0 で、R の左の端（i = −1）と範囲の外は起きない。i = m − 1 は、範囲が帯域幅より極端に広く、up = to + 4 h_k が丸めで to に等しいときに起きる（行 G5c の実装のミュータントで確かめた）。最後に n_k で割る（R は重み 1 / n_k を足す。丸めだけが違う）
    3. 畳み込み: 格子 j の値 = Σ_i y_i · φ((j − i) δ / h_k) / h_k（φ は標準正規の密度、i と j は 0〜m − 1）。R は長さ 2m の FFT で巡回の畳み込みを行うが（`kords` の 2m 点のうち、使う差は |j − i| ≤ m − 1 だけ）、直接の和と丸めを除いて同じ値になる。これは R 4.4.0 から（`old.coords = FALSE` が既定。R の NEWS の PR#18337「density() more consistently computes grid values for the FFT-based convolution」）で、`kords` を [0, (2m − 1)/(m − 1) · (up − lo)] の 2m 点に置くので、核の間隔がデータの格子の δ と等しい。R 4.3 までの `kords`（[0, 2 (up − lo)] の 2m 点、`old.coords = TRUE` で選べる）は間隔が δ の (2m − 2)/(2m − 1) 倍で、密度が約 0.999 倍ずれる。新しい間隔だけを移し、基準も R 4.4 以降で作る（§10）。核の値は差 d = 0…m − 1 の m 個を 1 度求め、積和は m² 回（`Points` 512 で約 2.6e5、4,096 で約 1.7e7 回）。FFT の実装を持たない。負の値は 0 にする（R の `pmax.int(0, …)`）
    4. 補間: `Points` 個の点 x_t = from + t (to − from) / (`Points` − 1)（t = 0…`Points` − 1）で、格子の値を線形に補間する（R の `approx`）
  - **帯域幅**: `Bandwidth` を与えたらそれ、null なら群ごとに R の `bw.nrd0`（`src/library/stats/R/bandwidths.R`）: h = 0.9 · lo · n^(−1/5)、lo = min(s, IQR / 1.34)。s は n − 1 で割る標準偏差、IQR は type 7 の 0.75 と 0.25 の quantile の差（行 G5b の厳密な quantile）で、どちらもスケールの空間の値。スケールの変換で有限の値にならない値（log の x の 0 以下の値など）は、n にも平均・平方和・順位にも、配りにも入れない（数えない値と同じ）。lo が 0 なら s、それも 0 なら群の最初の行の値の絶対値、それも 0 なら 1（R と同じ）。どちらの帯域幅にも `Adjust` を掛ける（ggplot2 の `adjust`、R の `bw <- adjust * bw`）。Vega の Scott の式（1.06 倍、`vega-statistics/src/bandwidth.js`）は取らない（`design-decisions.md`）
  - **値が少ない群**: 自動の帯域幅で有限の値が 2 つ未満の群は描かない（R の `bw.nrd0` は止まり、ggplot2 は警告して落とす）。`Bandwidth` を与えたら、値が 1 つの群も描く（ggplot2 は帯域幅によらず 2 つ未満の群を落とすが、R の `density()` は値が 1 つでも数の帯域幅で計算する。オーナーが決定）。有限の値のない群は描かない
  - **範囲**: [from, to] は層の全群の有限の値の最小と最大（スケールの空間）で、群に共通。群の曲線が同じ x を持つので、Position の `Stack`・`Fill` で積める（Vega も積むときは範囲をそろえるよう勧める、`vega-transforms/src/Density.js`）。ggplot2 は x のスケールの `dimension()`（全層の範囲）を使うが、行 G5b の bin の区切りと同じく層の中で閉じる。R の既定の `cut = 3`（範囲の外へ 3 h 延ばす）は取らない（ggplot2 と同じ）。最小と最大が等しいときは、[v − 3 h, v + 3 h]（h は描く群の帯域幅の最大）にする（R の既定の範囲。幅 0 の範囲では、点がすべて同じ x に重なる）
  - **核と空間**: 核はガウスだけ（R と ggplot2 のほかの核は作らない）。値・帯域幅・範囲は x のスケールの空間で、log の x なら log10 の値の KDE（ggplot2 も変換の後に Stat を計算する）、密度は log10 の単位あたり。time の x は列の単位の差（範囲の最小からの差）で計算し、密度は列の単位あたり
  - **出力**: `Output` が `Density`（既定）なら密度、`Count` なら密度 × n_k（ggplot2 の `count`。群の値の数の比が残るので、積むと層全体の密度の形になる）。行 G5b の `BinOutput` は、density と bin 2D でも使うので、行 G5c で `StatOutput` に改名する（公開前の改名）
  - **Position**: density の area は `Identity`・`Stack`・`Fill`（行 G5a の数の x の area の積み上げ。群が同じ x を持つので、x の和集合は `Points` 個）、density の line と smooth は `Identity` だけ（行 G5a の line）。既定は行 G5a のとおりで、分けた area は `Stack`、line は `Identity`（ggplot2 の `geom_density` の既定は identity。`PlotBuilder.Density` は line を描く）
  - **smooth**: 範囲 [from, to]（density と同じく層の全群の x の有限の値の最小と最大、スケールの空間）を `Points` 個に等分した点 x_t ごとに、窓 [x_t − `Window` / 2, x_t + `Window` / 2) にある行の y の平均を群ごとに求める（区間は行 G5b の bin と同じ [a, b)）。y はデータの値で平均する（行 G5b の summary と同じ）。NaN の y と有限でない x の行は数えない。窓に行がない点は NaN で、線が切れる（§5.1 の欠損の切れ目）。`Window` は x のスケールの空間の幅で、time の x では列の単位（行 G5b の bin の `Step` と同じ）。範囲の最小と最大が等しいときは、点がすべてその値に重なる（描く線の長さは 0）。窓の幅に既定を置かない（データによらないよい既定がない）。行の数の窓（pandas の `rolling`、Vega の `window`）は取らない（`design-decisions.md`）
  - **bin 2D**: x と y を、それぞれの `BinStatSpec`（行 G5b の区切りの選び方・区間・スケールの空間・time の暦の段）で区切り、セル（x の区切り × y の区切り）ごとに数える。区切りの範囲は、それぞれの列の有限の値の最小と最大で、x と y がともに有限の行だけを数える。軸の `BinStatSpec` の `Output` は `Count` に限る（違えば `ArgumentException`。セルの値は `Bin2DStatSpec.Output` で決める）。`Output` が `Count`（既定）ならセルの数、`Density` なら数 / (n · x の幅 · y の幅)（幅はスケールの空間、n は数えた行の数で、セルの面積の和が 1。1D の密度と同じ形）。ggplot2 の `density` は数 / 数の和で、面積で割らない（`R/stat-bin2d.R`）。数 0 のセルは描かない（ggplot2 の `drop = TRUE`）。既定の区切りは軸ごとに Vega の 10 で、ggplot2 の 30 は取らない（行 G5b と同じ理由）
  - **bin 2D の色**: セルの値は、層の連続の色の塗り（行 G7c の数の `FillBy` と同じ道）として `PlotSpec.ScaleColor` で写す。色のスケールが連続でなければ `ArgumentException`。凡例はカラーバー（§4.6）
  - **上限**: density の `Points` は 2〜4,096（格子 4,096 で積和が約 1.7e7 回）、smooth の `Points` は 2〜131,072（行ごとの仕事は窓の端の二分探索だけ）。派生の表は `Points` × 群の行（x と y の double で 1 行 16 B と、内側の line の層のピラミッド）で、smooth の最大は 131,072 × 256 群 ≈ 3.4e7 行、約 540 MB（とピラミッド）、density の最大は 4,096 × 256 ≈ 1.0e6 行、約 17 MB（行 G5a の数の x の積み上げの累積の列と同じく、データの行の数によらない上限）。bin 2D のセルの数（x の区切りの数 × y の区切りの数）は rect の上限 131,072 まで（行 G5b の区切りの数 × 群の数と同じく、数 0 のセルも数える。区切りは列の統計から決まるので、なめる前に確かめる）で、超えたら 2 つの区切りの数と上限を書いた `ArgumentException`。各軸の区切りの数は 10,000 まで（行 G5b）
  - **ビルダ**: `PlotBuilder.Density`（line と `Stat.Density`）、`Smooth`（line と `Stat.Smooth`）、`Bin2D`（rect と `Stat.Bin2D`。色はセルの値で決まり、凡例の行を持たないので `configure` を取らない）。仕様の型で `Label` を与えた bin 2D の層も、行 G9 の image と同じく凡例に層の行を出さない（凡例はカラーバー、PR #227 のレビュー）。density の area は仕様の型（`new AreaLayerSpec { X = …, Stat = Stat.Density() }`）で作る（行 G5b の bin の area と同じ）。`Stat.Density`（`bandwidth` が有限で正でない、`adjust` が有限で正でない、`points` が 2〜4,096 の外、`output` が定義にない）と `Stat.Smooth`（`window` が有限で正でない、`points` が 2〜131,072 の外）と `Stat.Bin2D`（`output` が定義にない）は `ArgumentOutOfRangeException`、`Stat.Bin2D` の `Output` が `Count` でない軸の `BinStatSpec` は `ArgumentException`。`with` で範囲の外を入れた仕様はコンパイルが `ArgumentException`
  - **スクラッチのコンパイル**: この形（`StatOutput` への改名、`DensityStatSpec`・`SmoothStatSpec`・`Bin2DStatSpec`、`Stat.Density`・`Smooth`・`Bin2D`、`required` を外した line の `Y` と rect の 4 つのチャネル、`PlotBuilder` の 3 つの口と省略した引数、`with` で `Points` を変える写し、§4.9 の例）を Core の中のスクラッチと、それを使うスクラッチの実行ファイルでコンパイルし、NativeAOT の発行と実行で警告 0 だった。`FillBy` は `ColumnRef` を取るので、カテゴリは `CategoryRef.ToColumnRef()` で渡す（§4.9 の例）
- **行 G6a の軸**（Issue #230）: 軸を上と右にも置き、二次軸を作る（要件 G-9）。二次軸は 2 種類で、matplotlib の `twinx`（独立した y 軸、`axes/_base.py`）と `secondary_yaxis`（変換の関数の軸、`axes/_axes.py`）の両方に当たる
  - **置き場所**: スケールの `Side`（`WithAxisSide`）。x は `Bottom` か `Top`、y は `Left` か `Right` で、向きに合わない値（x の `Left` など）は `ArgumentException`。null なら主の x は下、主の y は左、二次のスケールと変換の軸は主の反対の側。軸の設定をスケールに持つのは行 G3 と同じで、ggplot2 の `scale_x_continuous(position = "top")` と同じ置き方である
  - **独立したスケール**（二次のスケール）: `PlotSpec.ScaleX2`・`ScaleY2`。種類は連続のスケール（linear・log・symlog・pow・time・利用者の変換）で、型で band を取らない。`SecondaryX`・`SecondaryY` が真の層は、その向きをこのスケールで写し、このスケールの domain は、そこに載る層だけから行 G2〜G5c の規則（学習、nice、zero、基準線、Stat の派生の表）で学ぶ。主のスケールの domain は、載らない層だけから学ぶ。Vega-Lite の `resolve` の `"independent"` と同じく、独立したスケールは独立した軸を持つ。カテゴリの x の層は `SecondaryX` を取らない（band は主の x だけ）。主の x が band でも、`ScaleX2` に載る数の x の層は描け、band の検査とカテゴリは主の x の層だけから読む（Issue #248 で直した。それまでは band の検査がどの層の x も見て、`ScaleX2` の層を拒んでいた）。写すのも載るスケールで、`SecondaryY` の層の y の画素は `ScaleY2` の domain と変換で、`SecondaryX` の層の x の画素は `ScaleX2` で写す。M4 の境界（§5.5.1 の b）は x のスケールごとに 1 組で、`SecondaryX` の層は `ScaleX2` の境界で引く（主と二次の x が同じ列でも、domain が違えば画素列の境界は別）。層は x と y のスケールの組（主・二次の 4 通り）ごとの M4 の組に入り、組ごとの境界と原点で、すべての組を 1 回の取り出しで並べて走らせる（`PlotWorkerPool` の internal の `ExtractTogether`。組を順に取り出すと、主と二次の系列が並ばず、1e9 点の 2 系列で 1 フレームの CPU が約 4 ms 増えた。行 G6a の実装、`docs/benchmarks/g6a-axes.md`）
  - **変換の軸**: 主のスケールの `SecondaryAxis`（`WithSecondaryAxis(transform, title)`）。写像は主のスケールのままで、反対の側に、`Transform` で写した値の目盛りを出す（ggplot2 の `sec_axis`、`R/axis-secondary.R`「axes must be based on a one-to-one transformation of the primary axes」）。目盛りは、主の domain の両端を `Transform` で写した範囲 [a, b]（a > b なら入れ替える）を、軸の長さと目標の間隔で、ふだんの選び方（拡張アルゴリズム、§4.6）で選ぶ。`Nice` では広げない（domain は主のもの）。各目盛り t の画素は、`Transform.Inverse` で主のデータへ戻した値を主のスケールで写したもの。変換は狭義に単調（増加でも減少でもよい）とし、両端を写して戻した値が元の両端から、両端の絶対値の大きい方の 1e-9 倍より離れたら（端が 0 の domain がいちばん多いので、端ごとの相対にしない。PR #235 のレビュー）、層の番号でなく「ScaleY の二次軸」と書いた `ArgumentException`。確かめるのは両端の往復だけで、domain の中で折り返す変換（x² を 0 をまたぐ domain で）は検査を通り、目盛りが重なって並ぶ（狭義の単調は利用者の契約で、XML に書く）。目盛りの重なりの値（§4.6 の d）は、変換の空間の間隔でなく、戻した画素の位置で測る（主が log か変換が非線形なら、画面で等間隔にならない）。`Transform` が null なら写しの軸（ggplot2 の `dup_axis`）で、目盛りは主の軸と同じ。グリッドは引かない。time のスケールの変換の軸は取らない（`WithSecondaryAxis` が `ArgumentException`。日時の値を `double` の変換に渡す形がない）。目盛りの書式は `SecondaryAxisSpec.TickFormat`、なければ §4.6 の既定
  - **検査**（§4.8）: 次はどれも `ArgumentException`。`SecondaryY` の層があるのに `ScaleY2` が null（x も同じ）。`ScaleY2` があるのに、`SecondaryY` の層がない（学ぶ層がない。x も同じ）。すべての層が二次の y に載り、主の y に載る層がなく、主のスケールに与えた domain（`WithDomain`）もない（x も同じ。意味のない「値なし」の [0, 1] の軸を出さない。PR #231 のレビューでオーナーが決定）。同じ向きに `ScaleY2` と主の `SecondaryAxis` の両方がある（主の反対の側に置ける軸は 1 本）。二次のスケールの `Side` が主の軸と同じ側。二次のスケールに `SecondaryAxis` がある（変換の軸は主のスケールだけ）。色のスケールの中のスケール（`SequentialScaleSpec.Scale` など）の `Side` か `SecondaryAxis` が null でない（カラーバーは凡例の一部で、軸でない）
  - **グリッド**: 主の軸の目盛りだけから引く。二次の軸は、軸の線・目盛り・目盛りのラベル・タイトルだけを持つ。ggplot2 の二次軸もグリッドを持たず、2 組の目盛りのグリッドを重ねると、どちらの線か見分けにくい
  - **座標系**: flip では、置き場所は描かれる向きに従う。flip は x のデータを縦に描くので、x のスケールの `Bottom` は左、`Top` は右に、y のスケールの `Left` は下、`Right` は上に置く（ggplot2 の `coord_flip` で二次の y が上に移るのと同じ）。polar では、`Side` が null でないスケール、二次のスケール、変換の軸は `ArgumentException`（角度と半径の軸に上下左右がない）
  - **ビルダ**: `PlotBuilder.ScaleX2`・`ScaleY2` と、層のビルダ（`LineBuilder`・`AreaBuilder`・`FillBuilder`・`TextBuilder`・`ImageBuilder`）の `SecondaryX()`・`SecondaryY()`。`WithAxisSide` の定義にない値は `ArgumentOutOfRangeException`。`with` で入れた向きに合わない `Side` と、time の主の `SecondaryAxis` は、コンパイルが `ArgumentException`
  - **スクラッチのコンパイル**: この形（`AxisSide`、`ContinuousScaleSpec.Side`・`SecondaryAxis`、`BandScaleSpec.Side`、`SecondaryAxisSpec`、`WithAxisSide` の 2 つと `WithSecondaryAxis`、`PlotSpec.ScaleX2`・`ScaleY2`、`LayerSpec.SecondaryX`・`SecondaryY`、`PlotBuilder.ScaleX2`・`ScaleY2`、5 つの層のビルダの `SecondaryX`・`SecondaryY`、§4.9 の例と、仕様の型を直接書いた形）を Core の中のスクラッチと、それを使うスクラッチの実行ファイルでコンパイルし、NativeAOT の発行と実行で警告 0 だった。`LayerSpec.SecondaryX`・`SecondaryY` の XML は StyleCop の SA1623 の決まった文（「Gets or initializes a value indicating whether」）で始める
- **行 G3 の仕様**（Issue #111）: ガイドの設定は、§4.1 の表のとおりスケールに持つ（軸のタイトル・nice・書式）。`PlotSpec` の別の軸の仕様にしないのは、軸の中身がスケールの種類（数か日時か）で決まり、スケールと軸が 1 対 1 だからである（`design-decisions.md`）。§4.9 の例の `.Title("…")` は、`Title` のプロパティと同じ名前のメソッドを C# の型が持てないので、`WithTitle` にした。`WithTitle` は `WithDomain` と違い種類によらないので、拡張メソッド 1 つにする。`Title` と `Label` は null と空を「なし」とし、例外にしない。グリッドと軸を描くかはテーマ（§4.7）で決める。`LineLayerSpec.Style` の太さと破線の長さは、行 G3 から DIP で、`HeadlessRenderer` の `Scale`（§7.5）を掛けて記録する（倍率 1 なら行 G1 と同じ画素）

### 4.2 エンコーディングとスケール

- スケールは「学習」（データから domain を求める）と「写像」（値を range へ）に分かれる
- 連続のスケールの学習は、チャンクの統計（§3.2）を読むので O(チャンク数) で済む。カテゴリのスケールは辞書を読む
- **linear（行 G1）**: domain は明示（`WithDomain`）か学習である。学習は、そのスケールを使うすべてのレイヤーの列の値の範囲の和で、`Column<T>` はチャンクの統計（NaN を除く min / max）を、`UniformColumn` は最初と最後の値（`GetValue(0)` と `GetValue(Length − 1)`）を読む。統計がまだないチャンクは、ワーカーに計算させてから読む（§4.8）。長さ 0 の列は何も足さない。NaN でない値の数（統計の `Count`）がすべて 0 なら [0, 1]、min と max が等しければ [v − 0.5, v + 0.5] にする。チャンクの統計は NaN だけを除き ±∞ を含むので、学んだ min か max が有限でなければ、学習を失敗にし、列の名前と値を書いた `InvalidOperationException` を投げる（端が無限大の domain は、どの有限の値も同じ画素に写して何も描かない。黙って空の画像を出さず、`WithDomain` で明示する道を残す）。学んだ min と max が有限でも、幅 max − min が `double` で有限でなければ（−`double.MaxValue` と `double.MaxValue` を値に持つ列）、同じく列の名前と両端の値を書いた `InvalidOperationException` にする（§4.8 の「範囲の幅」、Issue #403）。写像は、値 v を `(v − min) / (max − min)` で [0, 1] に写し、パネルの画素へは倍精度で写す（x は左から右、y は下から上、§3.6）。zero・reverse・clamp は下の「行 G2 の位置のスケール」、nice は目盛りと一緒に行 G3（§4.6）
  - **domain の中の表し方**（行 D2、Issue #11）: コンパイルの中の domain は、§3.6 の原点と差の組（原点 `long`、下端の差、上端の差）で持つ。学習は端を列の型のまま比べる。`long`・`int`・`byte` の列の統計の min / max と、整数の `UniformColumn` の最初と最後の値は `long` で正確に読み、どれも整数の列なら `long` で比べる。`float` か `double` の列が混ざれば `double` で比べる（そのとき `long` の端は `double` に丸まる）。原点は §3.6 のとおり ⌊下端⌋ で、`long` の列だけなら原点は min そのもので、差は 0 と `max − min` の正確な差になる。値が 1 つ（v）なら下端の差と上端の差は v ± 0.5 から原点を引いた値（原点は ⌊v − 0.5⌋）。明示の domain（公開の `LinearScaleSpec.Domain` は `(double, double)` のまま）も、原点 = ⌊min⌋ として差に直す。日時の domain を `long` で正確に指定する口は、行 G2 の time のスケールが持つ
  - 写像は差で計算する: 値 v の画素は `(d(v) − 下端の差) / (上端の差 − 下端の差)` に幅を掛けた値で、d(v) は §3.6 の差である。点と domain は同じ原点で引く
- **位置のスケール**は、データの値を「スケールの空間」（log なら log10 した値、日時なら time のスケールの単位の値）に写す。スケールの空間の値は §3.6 の原点と差の組で持つ。ズームとパンはスケールの空間でのビュー範囲（§6.2）を変えるだけで、データを写し直さない。画面の座標は、ビューから座標系の変換（§4.4）で求める
- **行 G2 の位置のスケール**（Issue #94）: 連続の位置のスケールは、linear・log・symlog・pow（sqrt を含む）・time と、`IScale` で足した変換である。カテゴリのスケール（band・point）は行 G7b、色のスケール（ordinal・sequential・diverging）は行 G7c、目盛りと nice は行 G3
- **行 G7b のカテゴリ**（Issue #159）: カテゴリの位置のスケールは band で、カテゴリの x の bar が使う。カテゴリの x の line・step・point は行 R3e1（下の「行 R3e1 のカテゴリの位置」）、カテゴリの x の errorbar・rule は、並べ（dodge）と一緒に行 G5a で作る（§4.1 の「行 G5a の Position」）。y はカテゴリを取らない（横の棒は flip の bar で描く）。point も同じで、カテゴリを縦に並べるときは flip で描く（Issue #504 の決定 3）
  - **列**: `CategoricalColumn` は、行ごとのカテゴリの番号（`int` のチャンク）と名前の並びを持つ。メモリの上で不変で、`Version` は変わらない（追記は行 C5）。`Column.Categorical(values)` のカテゴリは、値の名前を序数の比較で昇順に並べたもの（R の `factor` の既定の水準と Vega-Lite の既定の並びが昇順。`src/library/base/R/factor.R`・`src/sort.ts`）。`Column.Categorical(values, categories)` は与えた順で、並びにない値は `ArgumentException`。カテゴリの名前の null・空・重複は `ArgumentException`。値の null は欠け（番号 −1）で、描かない（数の列の NaN と同じ）
  - **参照**: `ColumnRef<T>` は数の型に限るので、カテゴリの列は `CategoryRef`（`table.Cat("name")`）で指す。仕様の `BarLayerSpec.X` は型を忘れた `ColumnRef` のままで、カテゴリの列を指したら band で読む
  - **写像**（d3-scale の `src/band.js` と同じ意味）: カテゴリの数 n、x に沿った画素の数 W（flip では縦、polar では伸ばした空間の沿う向き）で、step = W / max(1, n − `PaddingInner` + 2 · `PaddingOuter`)、始まり = (W − step · (n − `PaddingInner`)) · `Align`、band の幅 = step · (1 − `PaddingInner`)。番号 i の band は [始まり + step · i, その + band の幅]。`Reverse` なら番号の順を逆にする（n − 1 − i）。既定の余白は Vega-Lite の bar の既定（`barBandPaddingInner` 0.1、`bandPaddingOuter` は内側の半分、`src/config.ts`・`src/scale.ts`）。d3 の既定は余白 0 で、棒が隙間なく並ぶ
  - **学習**: domain は列のカテゴリの並びの全部。使われないカテゴリも落とさない。ggplot2 は落とす（`drop = TRUE`）が、使われているかはデータを 1 度なめないと分からず、版ごとに O(N) の仕事が要る。落としたいときは、カテゴリの並びを与えて列を作り直す（`design-decisions.md`）
  - **検査**: band の x を使う層は、どれも同じカテゴリの並び（同じ列か、名前の並びが等しい列）を持つ。band のスケールに数の列、連続のスケールにカテゴリの列、bar の外の Geom にカテゴリの列（行 R3e1 から、line・step・point の x は取る）、y にカテゴリの列を渡したら、どれもコンパイルで、層の番号と列の名前と種類を書いた `ArgumentException`。カテゴリの x の bar の `Width` は null（棒の幅は band の幅）で、与えたら `ArgumentException`。x の列を持たない層（横の rule、独自 Geom）は、band の x のプロットにも置ける。`with` で範囲の外の余白を入れた `BandScaleSpec` も `ArgumentException`
  - **独自 Geom**: `GeomFrame.BandX(int)` と `BandWidth` で、カテゴリの band の画素を読む。`PixelX` と同じく、flip では縦、polar では伸ばした空間の画素を返す
  - **polar**: band は伸ばした空間の沿う向きで写すので、theta = x ではバラ図、theta = y では輪ごとのカテゴリになる。道は今のまま
  - **行 R3e1 のカテゴリの位置**（Issue #504 の決定 10）: カテゴリの x の line・step・point の点は、別の point のスケールを持たず、band の真ん中（`BandX(i) + BandWidth / 2`、text と同じ）に置く。既定の余白（内側 0.1、外側はその半分）では step = W / n、真ん中は (i + 0.5) · W / n で、Vega-Lite の point のスケールの既定（`pointPadding` 0.5。`src/scale.ts` 455〜463 行、v6.5.0）の位置 (i + 0.5) · W / n と同じ画素になる。軸・`BandX` と `BandWidth`・ヒットテストを 1 つに保ち、並べ（dodge）にも幅が残る。Vega-Lite も、bar と point を重ねると band が勝つ（`src/scale.ts` 105〜107 行）
    - **ビルダ**（Issue #800 の決定 1）: `PlotBuilder` の `Line`・`Step`・`Point` に、x を `CategoryRef` で取る口を `Bar(CategoryRef, …)` と同じ形で足す（§4.9）。列の検査も `Bar(CategoryRef, …)` と同じである
    - **131,072 行を超える point**（Issue #800 の決定 2）: 索引の道（§5.5.2）で描く。band の真ん中は番号 i の一次式（始まり + step · i + 幅 / 2。逆向きの band では i の代わりに n − 1 − i で、これも一次式）なので、番号を数の x として索引に入れ、写すときにこの一次式を掛ける（§5.5.2 の「行 R3e1 のカテゴリの x」）
    - **ヒットテスト**（Issue #800 の決定 3）: line と step は、描いた点のうちカーソルに最も近い点の行を返す（§6.3 の「カテゴリの x の line・step」）。point は、ほかの point と同じ道で答え、x は番号である
  - **変換**: log は log10(v)、symlog は sign(v) · log10(1 + |v| / C)（C は有限で正、既定 1）、pow は sign(v) · |v|^k（k は有限で正、sqrt は k = 0.5）。逆変換は 10^s、sign(s) · C · (10^|s| − 1)、sign(s) · |s|^(1/k)。どれも狭義に単調増加で、symlog と pow は 0 をまたいで連続である。log の 0 は −∞、負の値は NaN になる
  - **`IScale`**: 利用者の変換は `IScale` の `Forward`（データ → スケールの空間）と `Inverse` で足す。組み込みの log・symlog・pow も同じ形の internal の変換で、コンパイルは種類によらず 1 つの経路で扱う。契約は「狭義に単調増加」と「`destination` の長さは `values` と同じ」で、`Forward` と `Inverse` は互いの逆である。呼び出しは、M4 の出力（1 系列あたり最大 4W + 2 点）と境界（W + 1 個）と domain の端と segment・rect の要素の単位で、データの点ごとには呼ばない（§4.1）。行 G4 から、step の Middle の曲がり角・bar と errorbar の要素・rule の線（どれも 1 レイヤー 4W 以下、横の rule は 4H 以下）と、area と bar の `Baseline`、`GeomFrame` の `PixelX`・`PixelY`（利用者の Geom が写す値）では、1 値ずつ呼ぶ（PR #125 のレビュー）。1 値の呼び出しを軽く保つことも契約に書く。与えた domain の端の検査はノードごとに 1 回で、前の `Render` と同じノード（`Id` が同じ）なら飛ばす（PR #100 のレビュー）。呼ぶのは `Render` のスレッドだけで、`IScale` が投げた例外は `Render` からそのまま出る。単調でない変換は検査しない（読み出しの経路に O(N) の検査を入れないため）。そのときの線は保証しない
  - **time**: `Scale.Time(unit, epoch)` は、`long` の日時の列（`Column<long>` か整数の `UniformColumn`）を、単位と起点つきで読む linear である（§3.1）。写像と学習は linear と同じで、原点と差（§3.6）で正確に扱う。単位と起点は、`WithDomain(DateTime, DateTime)` を列の単位へ直すとき（と、行 G3 の目盛り）に使う。直し方は (日時 − 起点) のティックを単位へ換算し、下端は ⌊⌋（−∞ へ）、上端は ⌈⌉（+∞ へ）に丸める（範囲を外向きに丸める）。起点より前の日時は負になるので、0 へ向かう切り捨て（`long` の割り算）ではない。`DateTime` の `Kind` は見ない。結果が `long` に入らなければ（ns で 1678〜2262 年の外など）`ArgumentOutOfRangeException`。time のスケールを `long` の日時でない列に使うと、コンパイルが列の名前と種類を書いた `ArgumentException` を投げる
  - **原点**: linear と time は、データの単位で原点と差を取る（§3.6、行 D2）。log・symlog・pow と `IScale` は、データを原点 0 で読み（変換には値そのものが要る）、変換した後のスケールの空間の値で原点と差を取る。そのため 2^53 を超える整数の列（日時のティックなど）は、変換の前に `double` に丸まり、行 D2 の正確さ（要件 R-6）を持つのは linear と time だけである（PR #96 のレビュー）。domain はスケールの空間の両端（`Forward(min)`、`Forward(max)`）を `ScaleRange` にしたものである。学習の特別な場合（値がない、値が 1 つ）は、linear の規則をスケールの空間で当てる: 値がなければスケールの空間の [0, 1]（log なら 1〜10）、値が 1 つ（v）なら [f(v) − 0.5, f(v) + 0.5]。データの単位で ±0.5 すると、log の 0.3 の下端が負になり、変換が有限でなくなるからである
  - **境界と点**: 非線形のスケールの x では、画素列の境界をスケールの空間で等間隔に作り（下端の差 + (幅 / W) × k で、最後の k = W は計算せず上端の差を置く。§4.8 の「描く」）、原点を足して `Inverse` でデータの単位へ戻し、M4 に原点 0 で渡す（§5.5.1）。戻した境界が狭義に増加しなければ（極端なズームで逆変換が丸まる）、§4.8 の狭い domain と同じ `ArgumentException` にする。M4 の出力の X と Y は `Forward` でスケールの空間へ写し、原点を引いて画素にする。変換は計画が持つ 1 つの `double` の作業領域で行い、確保しない（不変条件 3）。境界は `Inverse` でデータの単位へ戻し、点は `Forward` で画素にするので、`Forward(Inverse(s))` と s の往復の誤差の分だけ、M4 が点を入れた画素列と、点の画素の写像が食い違い、境界のすぐそばの点が隣の画素列に写ることがある。§5.5.1 の「区切りは描画側が画素へ写すのと同じ変換で作る」は、非線形ではこの往復の誤差の分だけ緩む。往復の誤差は、log と symlog では max(|v|, C) の ulp で 2 + ln 10 · |f(v)| 以内（10^s が s の丸めを約 ln 10 · |s| 倍にする。log の C は 0）、pow では |v| の ulp で 2 + 1/k 以内（逆の指数 1/k が s の丸めを広げる）で、§10 の往復のテストがこの上限で判定する（|v| ≤ 1e6 で測った最大は log 9・symlog 9・pow 1、PR #100 のレビュー）（PR #96 のレビュー）
  - **有限でない変換の結果**: どのスケールでも同じ規則である。描画では、写した値が有限でない点を落として線を切る（§5.1 の折れ線の切れ目）。NaN と違い、M4 の 4 点はデータの単位で選んだ後に落ちる。NaN はピラミッドが min / max から除くので M4 は NaN を避けて選ぶが、log の 0 以下の値は選ばれた後に変換で落ちる。そのため、そういう値を含む画素列では、有限に写る値の中の min / max は保証せず（1 列に −5 と正の値があると、M4 の min は −5 で、落ちた後にその列の正の値の min は描かれない）、`M4Gaps.Connect` の「NaN を飛ばしてつなぐ」も効かない。欠損として扱いたい値は、列の側で NaN にする（PR #96 のレビュー）。学習では、domain の端の変換が有限でなければ、列の名前と値を書いた `InvalidOperationException` にする（log の学習した端が 0 以下のとき）。明示の domain は、`WithDomain` が端を変換して確かめ、有限でなければ `ArgumentException` を投げる（`TransformScaleSpec.WithDomain` は `IScale.Forward` を呼ぶ）。どちらも、変換した両端の差（スケールの空間の幅）が有限でなければ、同じ例外にする（§4.8 の「範囲の幅」。k = 1 の pow の [−`double.MaxValue`, `double.MaxValue`] など）
  - **作り方の口**: `Scale.Symlog(constant)` と `Scale.Pow(exponent)` は、値が有限で正でなければ `ArgumentOutOfRangeException`。`Scale.Time(unit, epoch)` は、`unit` が `TimeUnit` の名前のついた値でなければ `ArgumentOutOfRangeException`（`epoch` はどの `DateTime` でもよい）。`Scale.Transform(transform)` は null なら `ArgumentNullException`。これらの値は init を持たないので、作った後に変わらない。オプションは `with { Reverse = true }` のように変える
  - **zero**: 既定は偽で、linear・symlog・pow が持つ（log は 0 を表せず、time の 0 は起点で意味を持たないので持たない）。真なら、学習した domain を 0 を含むまで広げる（min を min(min, 0)、max を max(max, 0) に。整数の列だけなら `long` で）。明示の domain は変えない。値が 1 つ（v）のときは、先に 0 を含め、それでも幅がなければ（v = 0）スケールの空間で ±0.5 する。v = 5 なら [0, 5]、v = 0 なら [−0.5, 0.5]（linear）になる
  - **reverse**: 既定は偽で、連続の位置のスケールすべてが持つ。真なら、画素への写像の向きを反対にする（x は右から左、y は上から下）。境界と M4 は変えない
  - **clamp**: 既定は偽で、すべてが持つ。真なら、写した値を domain の両端に寄せてから画素にする。M4 の範囲の外の点（`Before`・`After`、§5.5.1）も端に寄るので、線は画面の端に沿う。偽なら今のとおり、端の外の点へ線を延ばし、描画先で切る。y の clamp も同じで、domain の外の min / max は上端か下端に寄る
- **行 G4 の学習**（Issue #120）: x と y の domain は、そのスケールを使うすべてのレイヤーのチャネルの範囲の和である。チャネルは、Step・Area・Bar の X と Y、Band と ErrorBar の X・YMin・YMax、Rect の XMin・XMax（x）と YMin・YMax（y）、Segment の X・XEnd（x）と Y・YEnd（y）、縦の Rule の X（x だけ）、横の Rule の Y（y だけ）。Area と Bar は `Baseline` も y に含め、Bar は x の範囲を棒の幅の半分ずつ外へ広げる（端の棒が半分切れないように）。`CustomLayerSpec` は `IGeom.Learn` が `GeomRanges` に足した範囲で、何も足さなければ寄与しない。範囲の読み方（チャンクの統計、`UniformColumn` の両端、`long` の正確な比べ方、値なし・値が 1 つ・無限大）は線と同じ。`Baseline` は、スケールが有限の値に写さないとき（log の 0）は学習に含めない。描くときにパネルの端に寄せる値（§5.5.3）で、含めると log の y の既定の area と bar が学習で投げる（Issue #124）。整数の `Baseline` は、`long` の範囲なら整数の端として足し、`long` の列の domain を正確なままにする
- **行 G5a の学習**（Issue #204）: 積んだ層（§4.1 の「行 G5a の Position」の `Stack`）の y の範囲は、列の統計でなく、積んだ結果の範囲（正の累積の最大と、負の累積の最小）と 0 の和である。積んだ結果はワーカーが作る（§5.5.3）ので、学習はその後になる（コンパイルは待ちの段の後に学ぶ、§4.8）。ワーカーは作るときに範囲も持ち、学習は O(1) で読む。`Fill` の y の範囲は、負の値がなければ [0, 1]、あれば [−1, 1]（[0, 1] の端は 0 と 1 の正確な値）。積んだ層の x の範囲は、積まないときと同じ（列の統計。数の x の bar は棒の幅の半分ずつ外へ）。`Dodge` は x も y も範囲を変えない（場所は band の中、数の x の bar の場所は x ± Width/2 の中）。y のスケールが log なら、積んだ範囲の 0 は学習に含めない（`Baseline` の 0 と同じ扱い、上の「行 G4 の学習」）
- **行 G5b の学習**（Issue #214）: Stat を持つ層は、派生の表（§4.3）から学ぶ。bin の x は区切りの端から端まで（bar の層と、区切りの真ん中に点を置く area と step の層のどちらも）、count と summary の x は band。y は Stat の出力の範囲と 0（count と bin は 0 から、summary は値の範囲で、bar は `Baseline` を含む）。積んだ層は行 G5a のとおり、積んだ結果の範囲と 0 から学ぶ。派生の表はワーカーが作るので、学習はその後になる（待ちの段の後、§4.8）
- **行 G5c の学習**（Issue #222）: density と smooth の x は範囲 [from, to]（スケールの空間からデータへ戻した値）。density の y は 0 と出力の最大（積んだ層は行 G5a のとおり積んだ結果の範囲）、smooth の y は有限の平均の最小と最大（NaN の点は除く）。bin 2D の x と y は、それぞれの区切りの端から端まで。bin 2D の色の domain は、描くセル（数 0 を除く）の値の最小と最大（行 G7c の数の `FillBy` と同じく、塗る列から学ぶ）
- **行 G6a の学習**（Issue #230）: 二次のスケール（`ScaleX2`・`ScaleY2`）の domain は、そこに載る層（`SecondaryX`・`SecondaryY`）だけから、主のスケールと同じ規則（与えた domain、学習、nice、zero、基準線、無限大の端の例外）で学ぶ。主のスケールは載らない層だけから学ぶ。x と y の学びは向きごとに独立で、`SecondaryY` だけの層は x を主の `ScaleX` から学ぶ
- **非線形のスケール**（log、symlog、sqrt、power）
  - M4 の経路（時系列）: ピラミッドは単調変換に対して不変なので（§3.3）、CPU が出力の頂点ごとに変換する
  - 生の点の経路（散布）: スケールの空間の値の写しをチャンクごとに遅延して作り、版を付けて持つ。シェーダでは変換しない。空間タイル索引を使う散布は、索引の写し（§3.4。スケールの空間の値を持つ）を読み、チャンクごとの写しを作らない。索引を使うのは、行の数が 131,072 を超える層である（行 R3a、§5.5.2）。チャンクごとの写しを GPU に置く道は作らない（Issue #431 の決定 3）
- 色・大きさ・形のスケールの写像は SIMD のカーネルで行い、結果はチャンクごとに持つ。色のスケールのうち連続のものは、GPU では 256 色のテクスチャの参照で行う。行 G7c の連続の色は、要素の数が 131,072 以下に限られるので、フレームごとに CPU で写す（下）。131,072 行を超える point の層の数の色（行 R3d2）は、写した色をチャンクごとに持たず、点ごとの色の番号（CPU の `ColorMap.Map` が引く 256 色の表の添字）をエンコードの写しに持ち、頂点シェーダが下の色の表を引く。写像と `Reverse` を変えても番号を送り直さず、domain・変換・`Mid` が変わったら番号を作り直す（§5.5.2 の「行 R3d2 のエンコードの列」、Issue #499 の決定 33）。行 G9 の数のラスタは、GPU で写す最初の形で、タイルの値（R32_FLOAT）を、シェーダが中のスケールの変換（linear・log・symlog・pow の 4 つ）でスケールの空間へ写し、下の sequential か diverging の式で t を求め、色の表のテクスチャの、写像の行を点で引く。CPU の `ColorMap.Map`（⌊t · 256⌋、t = 1 は 255、範囲の外は端の色、NaN は透明）と同じ添字になるよう、シェーダも t から ⌊t · 256⌋ を整数で求めて表を引く（テクスチャの補間を使わない）。利用者の `IScale` はシェーダで走らせられないので、数のラスタを塗る色のスケールが `TransformScaleSpec` なら、層の番号を書いた `ArgumentException`（Issue #196）
- **行 G7c の色のスケール**（Issue #168）: `ColorBy`・`FillBy`（§4.1）の値を色に写す。3 種で、すべての層の `ColorBy`・`FillBy` が 1 つの `PlotSpec.ScaleColor` を共有する
  - **既定**: `ScaleColor` が null なら、色の列がカテゴリなら `Scale.Ordinal()`、数（time の `long` を含む）なら `Scale.Sequential()`（viridis、linear）。色の列がなければ使わない
  - **検査**: ordinal に数の列、sequential か diverging にカテゴリの列を与えたら、列の名前とスケールの種類を書いた `ArgumentException`。色の列がカテゴリと数で混ざっても同じ。カテゴリなら、色の列はどれも同じカテゴリの並び（同じ列か、名前の並びが序数で同じ列）で、違えば `ArgumentException`（行 G7b の band と同じ）。中のスケールの検査（`with` の domain など）は位置のスケールと同じ（§4.8）。中のスケールが time なら、色の列は `long` の日時
  - **ordinal**: domain はカテゴリの列の並びの全部（使われないカテゴリも落とさない、行 G7b と同じ）。カテゴリ i の色は `Palette[i mod n]`（`Palette` が null ならテーマのパレット）
  - **sequential**: 値 v を中のスケールの変換でスケールの空間へ写し（位置のスケールと同じ変換、§4.2 の上）、domain の下端を 0、上端を 1 とする t を `Map.Map(t)` で色にする。`Reverse` は t を 1 − t にする。domain の外は端の色（matplotlib の under と over の既定と同じ）で、中のスケールの `Clamp` は使わない
  - **diverging**: 中点 m（`Mid` をスケールの空間へ写した値、null なら domain の下端と上端の真ん中）で分け、v ≤ m なら t = 0.5 · (v − 下端) / (m − 下端)、v > m なら t = 0.5 + 0.5 · (v − m) / (上端 − m)（d3-scale の diverging と同じ。`src/diverging.js`）。m が domain の内（下端 < m < 上端）でなければ、値を書いた `ArgumentException`（学習の後、配置の前）。`Mid` は `double` なので、`long` の日時の中点は 2^53 を超えると丸まる
  - **学習**: 数の色の domain は、色の列の範囲の和（位置のスケールと同じく、チャンクの統計と `UniformColumn` の両端を読む。O(チャンクの数)）。行 G9 から、数のラスタの列（`Raster.Values`）の範囲もこの和に入る（ラスタの位置の domain は `Extent` から、§4.1）。中のスケールが `Domain` を持てばそれを使う。`Nice` は、カラーバーの目盛り（§4.6）で domain を外側へ広げる。`Zero` は位置のスケールと同じ
  - **写す時**: 要素ごとの色は、記録の段で、見える要素だけを CPU で写す（131,072 以下。行 R3e4 の rule・segment・errorbar も同じ）。系列の色（ordinal）は記録で 1 回引く。どちらも確保しない
  - **差分**（§4.8）: 色の列の参照が変わったら「データ」（分ける系列を作り直す、§5.5.3）。中のスケールの domain・変換（種類と中身）・`Mid`・`Nice`・`Zero` が変わったら「スケール」。`Palette`・`Map`・`Reverse`・`Title` だけなら「見た目」（配置と記録だけ）
- **行 R3f の大きさと形のスケール**（Issue #448）: point の層の `SizeBy`・`ShapeBy`（§4.1、§5.5.2 の「大きさと形のチャネル」）の値を、直径と形に写す。色と同じく、すべての層の `SizeBy` が 1 つの `PlotSpec.ScaleSize` を、`ShapeBy` が 1 つの `PlotSpec.ScaleShape` を共有する
  - **既定**: `ScaleSize` が null なら `Scale.Size()`（linear、直径 2〜16 DIP）、`ScaleShape` が null なら `Scale.Shape()`（6 つの形）。そのチャネルを持つ層がなければ使わず、検査もしない（色と同じ）
  - **大きさ**: 値 v を中のスケールの変換でスケールの空間へ写し、domain の下端を 0、上端を 1 とする t を [0, 1] に留める。直径は √(`RangeMin`² + t · (`RangeMax`² − `RangeMin`²)) DIP で、面積が t に線形になる（ggplot2 の `scale_size` の `area_pal`、Vega-Lite の `size` と同じ。直径に線形の写像は取らない）。domain の外の値は端の大きさになり、中のスケールの `Clamp` は使わない（色と同じ）。domain の幅が 0 なら t = 0.5。値が NaN の点は描かない
  - **大きさの学習**: domain は、`SizeBy` の列の範囲の和（色の domain と同じ読み方。チャンクの統計、O(チャンクの数)）。中のスケールが `Domain` を持てばそれを使う。`Zero` は位置のスケールと同じ。`Nice` は使わない（凡例は目盛りの線を持たない）。列の版が変わったら、色と同じ段で学び直す
  - **形**: カテゴリ i の形は `Shapes[i]`。domain はカテゴリの列の並びの全部で（使われないカテゴリも落とさない。ordinal の色と同じ）、カテゴリの数が `Shapes` の数（既定は 6）を超えたら `ArgumentException`（形を使い回さない。ggplot2 が形で見分けられる上限とする 6 と同じ）。`ShapeBy` の列は、どれも同じカテゴリの並びでなければ `ArgumentException`（色と同じ）
  - **差分**（§4.8）: `SizeBy`・`ShapeBy` の参照が変わったら「データ」。`ScaleSize` の中のスケールの domain・変換・`Zero` が変わったら「スケール」。`RangeMin`・`RangeMax`・`Shapes`・タイトルだけなら「見た目」（配置と記録だけ）

### 4.3 Stat と変換

- Stat（bin、count、summary、density、smooth）はワーカーで動き、結果を版付きの派生の表として持つ。変換（filter、calculate）は要件にないので作らない（Issue #214 でオーナーが決めた。要る使い手が出たら、要件から足す）
- 利用者の計算は、チャンク単位のデリゲート（`(ReadOnlySpan<double> x, Span<double> result)` の形）で渡す。式木のコンパイルは使わない（AOT のため）
- 大規模データのための集約（M4、密度）は Stat と同じ枠で表すが、ビューに依存するので、コンパイルの段ではなく描画の段（§5.5）で行う
- **行 G5a の Position**（Issue #204）: 積み上げの結果（カテゴリの x のセルの和、数の x の累積の列）も、ワーカーが列の版ごとに作る派生の値である（§5.5.3）。Stat の枠（`IStat` と版付きの派生の表）は行 G5b で作り、行 G5a の積み上げはそれを待たずに、行 G7b のカテゴリごとの最小・最大と同じ、層の計画が持つ internal の仕事で作る。行 G5b の Stat の出力（bin の数など）を積むときは、Stat の派生の表を層の列として、同じ積み上げの道に渡す
- **行 G5b の Stat**（Issue #214）: 上の「版付きの派生の表」を作る。Stat を持つ層の計画は、ワーカーに Stat の仕事を出し、その結果を小さな派生の表（ネイティブの列。行の数は区切りかセルの数で、データの行の数によらない）にして、同じ層の Stat のない仕様をその表の上で作り、Geom のふだんの道と Position で描く（§5.5.3）。列の版が変わったら、派生の表と層の計画を作り直す（行 G5a の数の x の積み上げと同じ）。利用者の計算は `IStat`（§4.1）で、チャンクの値の一続き（`ReadOnlySpan<double>`）を状態に畳む形が、上のデリゲートの形にあたる
- **行 G5c の Stat**（Issue #222）: density・smooth・bin 2D も、行 G5b と同じ版付きの派生の表で、大きさは行の数によらない（density と smooth は `Points` × 群、bin 2D はセルの数）。ワーカーの仕事は §5.5.3

### 4.4 座標系

座標系の契約は「スケールの空間の位置（x, y, z）からクリップ空間への写像」で、倍精度の 4×4 の変換と、その変換の原点（§3.6）で表す。非線形の座標系は、変換に加えて頂点ごとの写像を持つ。

- cartesian: ビリオン級のすべての経路に対応する。z = 0 の正射影の変換を返す。flip は x と y の役割を入れ替える（行 G10、下）
- polar: 線と面は、x に沿った画素の区切りで M4 を引き、伸ばした（角度の画素, 半径の画素）の空間で cartesian と同じに計算して、記録の段で CPU が極座標へ写す（行 G11、下）。画素で抑えるので、要件 G-7 の 1e7 点を超えても 1 フレームの仕事は増えない。点は、層の行の数が 131,072 以下なら CPU で写し（行 R3a）、131,072 を超え 1e7 以下の層は索引の道で頂点シェーダが写す（行 R3e2。それまでは例外）。1e7 を超える polar の層は、要件 G-7 を書いた例外である。polar の層は密度を持たない（§5.5.2 の「索引の道の polar（行 R3e2）」、Issue #504 の決定 5）
- 3D の cartesian（§13.2）は、`CoordSpec` の新しい種類として、同じ契約で透視または正射影の変換を返す。2D の契約を変えずに足せる（不変条件 12、Issue #470 の決定 3）。行 K1 の公開の形は `Cartesian3DCoordSpec`（`Coord.Cartesian3D`）で、変換は公開の `Transform3D`（倍精度の 4×4、`long` の原点と `double` の差の組 3 つ、パネルの矩形）を `RenderList.SetTransform` に渡す（§13.2 の「行 K1」、Issue #509 の決定 2・24）。2D の cartesian・flip・polar は今の因子の写し方のままで、`Transform3D` を通らない
- **行 G4**（Issue #120）: cartesian の変換を Core の internal の型として作る。倍精度の 4×4 の変換を軸ごとの因子（domain の下端だけ動かす、domain の幅からパネルの幅への拡大、反転、パネルの端へ動かす）で持ち、x・y の原点（`long`、§3.6）と合わせて、スケールの空間の原点からの差を描画先の物理画素へ写す（パネルの矩形、reverse を含む。clamp は写す前に差に当てる）。Geom の CPU の写し方（§5.5.3）と `GeomFrame` が、これを使う。因子は今の線の写し方（§4.8 の「描く」）の式と同じ順に当てるので、画素は変わらない。因子を掛け合わせた行列の要素で写すと丸めが変わり、行 G1〜G3 の厳密に比べるテストで画素が 1e-14 ずれた（Issue #124）。行 R3a の常駐の点は、行列でなく、セルごとの基準の画素と倍率（因子を倍精度で畳んだ値）を GPU に渡す（§5.5.2 の「GPU での写し方と精度」）。公開の契約（`CoordSpec` と flip）は行 G10、polar は行 G11、GPU で 4×4 の行列を当てる公開の `SetTransform` は、最初の公開の使い手になる 3D の行 K1 で作る（Issue #431 の決定 11。行 R3 で作るとしていた Issue #136 の決定を変えた）
- **行 G10**（Issue #136）: 座標系の公開の仕様は `PlotSpec.Coord`（`CoordSpec`）で、行 G10 は `CartesianCoordSpec` の flip を作る。ggplot2 の `coord_flip` と同じく（リファレンスの `coord_flip` のページ: 「`scale_x_*()` functions apply to the vertical direction, whereas `scale_y_*()` functions apply to the horizontal direction」）、flip は x のデータを縦の軸（パネルの左、値が増えると上へ）、y のデータを横の軸（パネルの下、右へ）に置く。`ScaleX` は x のデータに当たったままで、reverse・clamp もデータの側に付いたまま、軸の場所だけが替わる。変換は、x のデータを縦の画素へ、y のデータを横の画素へ写す因子で持つ（cartesian の内部の型のまま）。4×4 の変換の公開の契約（不変条件 12）は、最初の公開の使い手になる行 K1 の `SetTransform` と一緒に出す（行 R3a の常駐の点の命令は internal で、公開の使い手にならない。Issue #431 の決定 11）。G10 の公開の口に 2D だけの型は足さない
  - **仕様として持つ理由**: ggplot2 のリファレンスは `coord_flip` を superseded とし、Geom と Stat の `orientation` で x と y を入れ替える形を勧める（同じページ: 「`coord_flip()` can easily be replaced by swapping the x and y aesthetics」）。HyperPlot の Geom は向きを推定しない。x に沿う Geom は x の単調性と画素の境界で大きなデータを抑えるので（§5.5）、向きを Geom ごとに持たせると、その道を Geom ごとに 2 通り持つことになる。座標系の 1 か所で向きを決め、Geom の計算は 1 通りに保つ
  - **大きなデータの道**: Geom は「沿う向き（x のデータの軸）× 横切る向き（y のデータの軸）」の座標で、flip によらず同じに計算する（§5.5.1・§5.5.3）。flip では沿う向きが縦になり、M4 と画素列ごとの Geom は画素行（H 本、境界は H + 1）ごとになり、4W の上限は 4H になる。記録の段で座標を入れ替える: 折れ線と矩形は CPU で点の横と縦を入れ替え、area と band の台形は `RenderList.DrawColumns` の向き `ColumnAxis.Horizontal`（辺が横の台形）で記録する（§5.1）。切り抜きはパネルの矩形のまま
  - **Geom の意味**: データの意味を保ち、画面の向きだけを入れ替える。bar は横向きの棒（`Baseline` は縦の線）、errorbar の端は縦の短い線、`VRule`（x の列）は横の線、`HRule`（y の列）は縦の線、step の `Mode` はデータの順（After は x に沿って進んでから y）。凡例の見本は変えない
  - **`IGeom`**: `GeomFrame.PixelX`・`PixelY` は「そのデータの軸に沿った画素の位置」で、flip では `PixelX` が縦の座標、`PixelY` が横の座標を返す。`Flipped` がそれを示す。`Map(x, y, out pixelX, out pixelY)` は描画先の点（横, 縦）を返し、flip でも G11 の polar でも同じに使える。`Map` は `double` だけで、`long` の値は `PixelX(long)`・`PixelY(long)` と `Flipped` で組み立てる（多重定義を 4 つに増やさない）。`Left`・`Top`・`Width`・`Height` は、flip によらずパネルの矩形
- **行 G11**（Issue #145）: polar の公開の仕様は `PolarCoordSpec`（`Coord.Polar`）で、`Theta`（角度に写すデータの軸、`PolarTheta.X` か `PolarTheta.Y`、既定 X）、`Start`（12 時からのずれ、ラジアン、既定 0）、`Clockwise`（既定 真）、`InnerRadius`（内側の穴の半径の外側の半径に対する割合、0 以上 1 未満、既定 0）を持つ。ggplot2 の `coord_polar` の `theta`・`start`・`direction` と、`coord_radial` の `inner.radius` に当たる（リファレンスの `coord_polar` のページ: 「Offset of starting point from 12 o'clock in radians」「1, clockwise; -1, anticlockwise」。`coord_radial` のページ: 「A `numeric` between 0 and 1 setting the size of a inner radius hole」）。`coord_radial` の `end`・`thetalim`（扇の一部だけ）は持たず、一周を描く。reverse と clamp はスケールに付いたまま（行 G10 と同じ）。flip とは組み合わせない（`Theta` の選び方で同じことができる）
  - **伸ばした空間**: 円の中心はパネルの中央、外側の半径 R（物理画素）は §4.6 の配置が決め、内側の半径は r0 = ⌊`InnerRadius` · R⌋ とする。theta = x では、沿う向き（x のデータの軸）は外周の長さ L = ⌈2πR⌉ 画素、横切る向き（y）は R − r0 画素。theta = y では、沿う向きが R − r0 画素、横切る向きが L 画素。Geom はこの（沿う, 横切る）の画素で、cartesian と同じに計算する（M4 の境界は沿う向きの画素の数 + 1 本、上限の 4W は 4 · 沿う向きの画素の数）。記録の段で、角度の画素 a と半径の画素 c を、θ = σ · (`Start` + a / L · 2π)（`Clockwise` なら σ = 1、偽なら −1。θ は 12 時から描画先で時計回りに測る。ggplot2 と同じく `Start` も向きに沿って当てる）と r = r0 + c に写す。角度の画素は 0 から L、半径の画素は 0 から R − r0 で、reverse は行 G10 の `Descending` と同じく向きで持つ
  - **大きなデータの道**: theta = x では角度の区切りが外周でも 1 画素なので、内側ではそれより細く、M4 の点を結ぶ線が元の線と同じ画素を覆う理由（§5.5.1）がそのまま成り立つ。theta = y では半径の区切りが 1 画素の輪で、輪の中の角度の端を結ぶ線は、下の補間で輪に沿った弧になる。1,920 × 1,080 で L は約 3,400、R − r0 は約 540 で、どちらも画素で抑えられる
  - **線分の補間**: 折れ線の隣り合う点は、伸ばした空間で直線、つまり極座標で角度と半径がそれぞれ線形に変わる線で結ぶ。CPU は、線分を n 個の小片に等分してから写し、小片の弦と曲線のずれを ε = 0.25 物理画素以下にする。半径が Δr、角度が Δθ（ラジアン）変わる線分の曲線は、t ∈ [0, 1] で点 = 中心 + (r0 + Δr t) · (sin θ(t), −cos θ(t)) と書け、2 階の微分の大きさが 2|Δr||Δθ| + r Δθ² 以下（r は両端の半径の大きい方、物理画素）なので、等分した小片の弦とのずれは (2|Δr||Δθ| + r Δθ²) / (8 n²) 以下である。そこで n = max(1, ⌈√((2|Δr||Δθ| + r Δθ²) / (8ε))⌉) とする。半径だけが変わる線分は 1 片、半径 540 の円（Δθ = 2π）は 104 片。
    - **小片の数**: theta = x の M4 の線分は、区切りの中か隣の区切りへなので Δθ ≤ 2 / R、Δr ≤ R で、n ≤ 2。小片は線分の数（4L + 2 以下）の 2 倍以下である。theta = y では、1 画素の輪の中で角度を往復する線分が弧になり、輪ごとに |Δθ| の和は 6π 以下（first → min → max → last）なので、小片の数は Σ 6π √(r / (8ε)) + 線分の数 で、1,920 × 1,080（R ≈ 540）で約 11 万本。どちらも画素で抑えられる
    - **長さで分けない理由**: ggplot2 の `R/coord-munch.R` の `coord_munch` は、座標系の `distance` で測った長さを `segment_length = 0.01` で割った数に分ける（1 片以上 10,000 片以下）。2 物理画素ずつに分けると、M4 の線は区切りごとに横切る向きを往復するので、描いた長さが約 3 × 横切る向きの画素 × 区切りの数になり、1,920 × 1,080 で小片が 140 万〜270 万本（1 フレーム 28〜55 MB）になる（PR #146 のレビュー）。弦とのずれは長さでなく曲がりで決まるので、曲がりで分ける。ggplot2 は CPU の 1 回きりの描画で、毎フレームの転送の上限がない
    - 円のグリッド、角度に沿った bar の縁、step の角度の段、theta = y の輪の中の線は弧になる
  - **塗り**: 伸ばした空間の矩形と台形（bar・rect、area と band の画素の区切りの台形）は、`RenderList.DrawSectors` の極座標の台形として記録する（§5.1）。1 つの層の塗りは 1 回の呼び出し、つまり 1 つの形にする（行 G11 の実装の PR で決めた）。隣り合う bar（画素列ごとの棒や、幅 1 の棒）の境も放射線で、画素の境に乗らないので、別の呼び出しにすると筋が出る。そのため polar の rect の重なりは 1 回だけ塗られ、cartesian の `DrawRect`（重なりを 2 回塗る）と違う。呼び出しの数も層の数で抑えられる（要素ごとに呼び出すと、1 つに 3 つの段を描き、131,072 個の rect で 39 万回の描画になる）。行 G5a の実装で、1 つの形は 1 つの色に限った。`DrawRect` は、待っている台形と違う色の矩形が来たら、待っている形を記録してから新しい形を始める。行 G11 の実装は層の最後の色で全部を塗っていたので、積み上げた群（行 G5a）と、数の値で塗る bar と rect（行 G7c）は、polar で 1 色になっていた（Issue #208）。色が隣で変わるたびに呼び出しが 1 つ増えるので、数の値で塗る rect 131,072 個を polar で描くと、最悪で 131,072 回の呼び出し（39 万回の描画）になる。色の数で抑えるには、色ごとにまとめて記録する形が要る（同じ色の台形を 1 つの形にすると重なりの塗り方が変わる）
    - theta = x では、伸ばした空間の矩形と台形はそのまま 1 つの極座標の台形になる（角度の区切りが辺、横切る向きが半径）。theta = y では、台形の辺が半径（1 画素の輪）で、縁が角度を半径に沿って線形に変える。これは「半径が角度に線形な台形」の形ではないので、縁が交わる所で切り、四隅の角度で縦に切った帯（各帯では半径の範囲の上下がそれぞれ 1 つの辺か縁で、角度に線形）に分ける。1 つの台形は 6 つまでの極座標の台形になり、和集合（§5.1）なので切れ目は見えない
    - 角度の幅が一周を超える矩形（clamp しない domain の外まで伸びる bar）は、一周（の 1 − 10⁻⁶ 倍。float に丸めても 2π を超えないように）に切る。`DrawSectors` は一周を超える台形を描かないためである
    - 1 本の線分の小片の数は 8,192 までにする。domain の中では、半径 540 の円で 104 片、半径 4,000 でも 300 片ほどで届かない。clamp しない domain の遠い外の値で、数が限りなく増えないための上限である。polar の segment の層（数の色と定数の色）は小片を送らず、segment ごとに両端の角度と半径を送り、シェーダが弦を作る。送る量は要素の数で抑えられ、弦の四角の数（segment 1 つに 8,192 まで）だけが要素に比例する（§5.3 の「らせんの segment」、Issue #810 の決定 9・12・13・15、Issue #816）
  - **Geom の意味**: データの意味を保つ。theta = x の bar は角度の幅を持つ扇（バラ図）、theta = y の bar は輪の一部、`VRule` は theta = x で放射線、`HRule` は同心円。errorbar の端は伸ばした空間の短い線なので、theta = x では弧になる。凡例の見本は変えない
  - **`IGeom`**: `GeomFrame.Polar` が真なら、`PixelX`・`PixelY` は伸ばした空間の（x のデータの軸, y のデータの軸）の画素を返し、`Map` は描画先の点を返す。`Flipped` は偽、`Left`・`Top`・`Width`・`Height` はパネルの矩形。`Map` で写した点どうしを直線で結ぶと弦になる。曲げたい独自 Geom は自分で分ける（分ける補助の口は、使い手が出るまで足さない）
  - **切り抜き**: パネルの矩形と、外側の縁。clamp しない domain の上端より外の値（半径の画素が R − r0 と許容差 0.25 画素より外）は、内側の縁の内と同じく domain の外として描かない。行 G11 では円の外へ出てパネルの矩形の中まで描いたが、行 I1b で半径を拡大すると、ビューの外のデータが円の外のパネル全体に広がるので、内側の縁と同じ規則にした（Issue #278、オーナーの決定）。許容差（`PolarTransform.OuterTolerance`）は、domain の上端にちょうど来る点が丸めで切れないためで、ゴールデン画像の場面の結果は変わらない。線を小片に分けるときの弦とのずれ（`Tolerance`）と値は同じ 0.25 画素だが、意味が違うので別の定数にする
    - 半径の画素が 0 未満（内側の縁より内。`InnerRadius` の穴の中と、半径が負になる所）は domain の外で、描かない（PR #150 のレビュー、オーナーの決定）。cartesian の domain の外がパネルの端で切られるのと同じ考えで、1 つの規則で穴の中も半径が負になる所も扱う。半径が負のままだと、点が中心をまたいで反対側（角度 θ + π）に描かれ、中心で切れる塗りと食い違った
    - 線は c = 0 の所で切れる。c は線分に沿って伸ばした空間で線形なので、交点は正確に求まる。塗りは c = 0 で切る。theta = x の台形は縁が 0 をまたぐ角度で切ってから、縁を 0 で下から押さえる（切れ目の間では縁の符号が変わらないので直線のまま）。theta = y の台形は辺を c = 0 まで上げる。`GeomFrame.Map` は c < 0 の点を NaN にする
    - 外側の縁も同じに切る（行 I1b）: 線は外側の縁をまたぐ所で切れて途切れ、塗りの台形は縁が外側の縁をまたぐ角度で切ってから外側の縁で上から押さえる（1 つの台形が 3 つまでに分かれる）、`GeomFrame.Map` は外側の縁より外の点を NaN にする

### 4.5 ファセットと複数のプロット

- ファセットは、分ける列のカテゴリごとの行を、行 G7c の分けた層の道（§5.5.3 の「カテゴリで分けた系列」）で 1 つのパネルの層にする。カテゴリが行の区間に並べば写さずに区間で読み、混ざれば X と Y を集めた列を作る。パネルごとにピラミッドと M4 の系列を持つ（行 G6b で決めた。以前の「値ごとに選択ベクトル（行の位置の並び）を作る」形は、1e9 行で 8 GB の位置の並びに加え、ピラミッドのために Y を集めることになるので取らない、`design-decisions.md`）
- 大規模データのファセットでは、パネルごとのピラミッドと集める列の仕事を、ワーカーが並列に作る
- 各パネルはそれぞれのビュー範囲を持つ。描く domain の共有は `FacetSpec.Scales` で決め（行 G6b）、操作中の共有はパネルのビューをリンク（§6.4、行 I3b）でつなぐことで表す
- **行 G6b のファセット**（Issue #238）: 要件 G-8 の wrap と grid、軸の shared と free
  - **口**: `PlotSpec.Facet`。`FacetWrapSpec` は 1 つのカテゴリの列 `By` の値ごとのパネルを、`ColumnCount` 列で行を折り返して並べる（ggplot2 の `facet_wrap`、Vega-Lite の `facet` と `columns`）。`FacetGridSpec` は `Rows` と `Columns` のカテゴリの組ごとのパネルを格子に並べる（`facet_grid`、Vega-Lite の `row` と `column`）。分ける列はプロットの表のカテゴリの列だけで、数の列・別の表の列は `ArgumentException`（表の列の長さは `DataTableBuilder.Build` がそろえるので、長さの違う列は作れない）
  - **パネルの並び**: カテゴリの番号の順。wrap は左から右、上から下（ggplot2 の `as.table = TRUE`、`dir = "h"`）。`ColumnCount` が null なら、R の `n2mfrow`（`src/library/grDevices/R/utils.R`）の値を ggplot2 の `wrap_dims` と同じく使う: n 枚が 3 以下なら 1 行 n 列、6 以下なら 2 行 ⌈n / 2⌉ 列、12 以下なら 3 行 ⌈n / 3⌉ 列、それより多いと ⌈√n⌉ 列 ⌈n / ⌈√n⌉⌉ 行。`ColumnCount` を与えたら ⌈n / `ColumnCount`⌉ 行
  - **パネルの鍵**: wrap のパネルは `By` のカテゴリで、行 G7c のカテゴリの区間の表（列が持つ）をそのまま使う。grid の `Rows` か `Columns` の片方だけなら、その列で同じ。grid の両方があれば、組を 1 つの鍵「行のカテゴリの番号 × 列のカテゴリの数 + 列のカテゴリの番号」にして、wrap と同じ 1 段の道（§5.5.3）に乗せる。鍵の区間の表（鍵ごとの最初の行・最後の行・行の数と、集める道のチャンクごとの数）は、ワーカーが 2 つの列を 1 度なめて（O(N)）作る。列の組のものなので、列でなく計画が持ち、同じ 2 つの列の仕様の差分では使い回す。どちらかの列が欠け（−1）の行は、どのパネルにも入らない
  - **区間のパネルの層**（Issue #243）: 区間に並ぶパネルでは、どの層も写さずにパネルの行の区間だけを読む。単純な Geom の計画（行 G7c の区間の道）に加え、Stat（行 G5b・G5c）のパス、積み上げ（行 G5a の stack と fill）の x の和と群、色の分割（行 G7c）のカテゴリの区間の表と集める道も、行の区間を受け取り、区間の外の行を読まない。区間の中の色のカテゴリの区間の表は、列が持つ全体の表とは別に層の計画が持ち、カテゴリの列は不変なので作り直さない
  - **行を持たない層**（Issue #243）: image（行 G9）と custom（`IGeom`）の層は、分ける行がないので、どのパネルにも同じものを描く（ggplot2 が、ファセットの列を持たないデータの層をどのパネルにも描くのと同じ）。free の向きでは、どのパネルの範囲にもその層の範囲が入る。ラスタの mipmap は全パネルで 1 つ。見えるタイルも 1 つの常駐キャッシュ（§5.2）を全パネルで共有し、同じラスタの同じ段のタイルは 1 度だけ送る。1 フレームに送る量は `FrameUpload`（4 MB）の予算のままで、パネルの数で増えない（小さいパネルは粗い段を選ぶので、画素の数で抑える §5.5.3 の規則もそのまま）
  - **行のないカテゴリ**: パネルにしない（ggplot2 の `drop = TRUE`）。行の数は、上の鍵の区間の表から読む。grid では、行のない行と列を落とし（行と列は、組に行があるかで残す。行の列のカテゴリの行がすべて列の列の欠けなら、その行は落とす。PR #247 のレビュー）、行と列の組に行がないセルは空のパネル（パネルの背景とグリッドと軸だけ）として残す。どのカテゴリにも行がなければ、見出しのない空のパネルを 1 つ描く
  - **上限**: パネルは 256 枚まで（grid は残った行の数 × 列の数）。16 × 16 の格子では、1,920 × 1,080 でもパネルが幅約 100 画素・高さ約 50 画素になり、それより多いと目盛りも見出しも読めない。誤って行の数ほどのカテゴリの列で分けたときに、配置と M4 の組が増え続けることも防ぐ。超えたら、パネルの数と上限を書いた `ArgumentException`。色で分ける層は、パネルの中で行 G7c のとおりに分ける
  - **軸の共有**: `Scales` が `Fixed`（既定）なら、x と y のどちらも全パネルの学んだ範囲の和を 1 つの domain にする。`FreeX` は x を、`FreeY` は y を、`Free` は両方を、パネルごとにそのパネルの層だけから学ぶ。与えた domain（`WithDomain`）は、どのパネルにもそのまま当てる。nice は、共有する domain には 1 回、free の domain にはパネルごとに当てる。二次のスケール（行 G6a）も、同じ向きの free に従う。band のスケール（行 G7b）は、`Scales` によらず、どのパネルも列のカテゴリの全部を domain にする（§4.2 の規則のまま。パネルで使われたカテゴリだけにするには（パネル、カテゴリ）の数が要り、行 G7b が避けたなめ直しになる）。`FreeX` と `FreeY` は連続のスケールにだけ効き、主の x が band なら、x の向きの二次のスケール（行 G6a）も共有する（計画とガイドは同じ 1 つの決まりを読む、PR #247 のレビュー）
  - **Stat**: パネルの中で、行 G5b・G5c のとおりに群ごとに計算する（ggplot2 もパネルごとに Stat を計算する）。bin の区切りと、density と smooth の範囲は、その向きが共有なら全パネルの行（区間か集めた列）の範囲の和で全パネルに共通、free ならパネルのデータの範囲で決める。どのパネルにも入らない行（分ける列の欠け）は、共有の範囲にも入れない。和は層ごとに 1 回求め、全パネルで使う
  - **Position**: パネルの中で働く（行 G5a）。パネルをまたいで積まない
  - **座標系**: flip と polar のどちらとも組める。どのパネルも同じ座標系で描く
  - **凡例**: 図に 1 つで、右に置く（パネルごとに出さない）
  - **検査**（§4.8）: grid の `Rows` と `Columns` が両方 null、分ける列がカテゴリの列でない・別の表の列、パネルが 256 枚を超える、`with` で入れた 1 未満の `ColumnCount`・定義にない `Scales` で `ArgumentException`。`Facet.Wrap` の `columns` が 1 未満と `scales` が定義にないのは `ArgumentOutOfRangeException`
  - **ビュー**: パネルごとにビューを持つ（§6.2）。ズームとパンがパネルの間でどう動くか（共有する domain を一緒に動かすか）は、行 I1（ズームとパン）と行 I3b（パネルのビューのリンク）で決める。共有する軸は、行 I1b で、あるパネルを動かすと共有するパネルも一緒に動く（§6.2）。行 I3b は、ファセットのパネルも `LinkGroup` に入れられる形を足すだけで、既定の動きは変えない（Issue #364 の決定 2）。共有する軸とリンクを合わせた閉包の中で、各パネルは 1 回だけ動く（§6.4、Issue #373 の決定 10）。どちらの行もロードマップでファセットを名指ししている

- **行 G6c の図**（Issue #254）: 要件 G-9 の「複数のプロットを並べた構成（concat・subplots）」
  - **口**: `FigureSpec`。`ConcatFigureSpec` はプロットを左から右、上から下に `Columns` 列で並べる（Vega-Lite の `concat` と `columns`。`hconcat` は `Columns` が null、`vconcat` は 1）。`GridFigureSpec` は `Rows` 行 `Columns` 列の格子に、`FigureCell` を置く。セルは `RowSpan` 行 `ColumnSpan` 列をまたげる（matplotlib の `GridSpec` の `gs[0, :]` と同じ）。セルに置くのは `PlotSpec` だけで、図の中に図は置かない（入れ子の並べ方は grid のまたぎで作る。ファセットを持つプロットは置ける）。描くのは `HeadlessRenderer.Render(FigureSpec)`（§7.5）
  - **セル**: どのセルも同じ大きさで、行と列の大きさの比は持たない（Vega-Lite の既定の `align: "all"`）。大きいプロットはまたぎで作る。concat の欠けた最後の行は左に寄せ、列の数はプロットの数を超えない（Vega-Lite と同じ）
  - **図の設定**: `Title`（図の上に 1 つ）、`Theme`（描画先の背景、図の余白、タイトルの文字）、`Spacing`（セルの間、DIP）。軸・凡例・プロットのタイトルは、各プロットの `Theme` で描く
  - **セルの中**: 各プロットは、自分のセルの矩形を描画先の全体の代わりにして、1 枚の図と同じ配置で描く（§4.6）。タイトル・軸・凡例・テーマはプロットごとで、軸のラベルの幅が違えば、セルの間でパネルの端はそろわない（Vega-Lite の `bounds: "full"`。そろえる配置は取らない、`design-decisions.md`）
  - **独立**: 位置と色のスケール、凡例、Stat、ファセットはプロットごとで、プロットの間で共有しない（Vega-Lite は位置のスケールを既定で独立、色を共有にするが、ここではすべて独立）。同じ domain にしたいときは各プロットに同じ domain を与え、操作中の共有はリンク（§6.4、行 I3b）で表す
  - **データとワーカー**: 各プロットは自分の表を持ち、自分の計画（§4.8）でコンパイルする。図の中の同じ列のピラミッドは 1 つで、全プロットが共有する（§5.5.3）。全プロットの全パネルの M4 の組は、1 回の `ExtractTogether`（行 G6a）で取り出す。プロットごとの上限（text の層の 4,096 行など）はプロットごとのまま。グリフの atlas のページ（§5.6）と、ラスタの常駐キャッシュ（§5.2 の `ResidencyCache`）はバックエンドの 1 つを全プロットで共有するので、atlas のページの上限と 1 フレームの送る量の上限（4 MB）は図の全体に当たる。行 R3b2 から（Issue #656）、送る量の上限は、同じバックエンドのキャッシュを使うほかの計画（ほかのビューやレンダラー）とも合わせて、キャッシュの 1 フレーム（ふつうは 1 tick）に当たる（§5.5.2 の「キャッシュを分け合う計画」。「tick のずれ」の間は、ホストの 1 tick が 2 つのフレームにまたがる）
  - **検査**（§4.8）: プロットが 0 個か 257 個以上（256 個は 16 × 16 の格子で、1,920 × 1,080 でもセルが約 110 × 60 画素になり、それより多いと読めない。ファセットのパネルと同じ数）、全プロットのパネルの数の和が 257 枚以上（ファセットを持つプロットを並べても、図の全体のパネルは 256 枚まで。同じ理由で、M4 の組と配置も増え続けない）、`Columns`・`Rows`・またぎが 1 未満、セルの位置が負、セルが格子の外に出る、セル同士が重なる、`Spacing` が有限で 0 以上でない、で `ArgumentException`（`with` で入れた値も、コンパイルが確かめる）。同じ `PlotSpec` を 2 つのセルに置くのは許し、それぞれを別の計画で描く。各プロットの検査は、今の 1 枚の図と同じ
  - **後の行**: 図のプロットの間のビュー・カーソル・選択のリンクは行 I3b（`PlotEngine.Links`、§6.4）、ホストでの図の表示は行 W1a（`HyperPlotView.Spec` に `FigureSpec` を置く、§7.2）、図のどのプロットを操作しているかの当たり判定とそのプロットの操作は行 I1 で作る

### 4.6 ガイドと配置

- **行**: 目盛りと、それに合わせて domain を広げる nice（要件 G-6）は、軸と一緒に行 G3 で作る。選び方が文字の幅（テキストの計測、行 T1）を使うからである（Issue #94）。nice の刻みは目盛りの刻みと同じものにし、domain の端が目盛りに乗るようにする
- **行 G3 の範囲**（Issue #111）: x（パネルの下）と y（パネルの左）の軸（軸の線・目盛り・目盛りのラベル・グリッド・軸のタイトル）、プロットのタイトル、線のレイヤーの離散の凡例（パネルの右）、配置、テーマ（§4.7）、nice、行 G2 の 6 種のスケールの目盛りと書式を作る。ほかの行が受け持つもの: 連続のカラーバーは行 G7c（色のスケールと一緒に）、テーマが決める系列の既定の色は行 G7a（パレットと一緒に。それまで線の既定の色は黒のまま）、二次軸（要件 G-9）と上や右に置く軸は行 G6a、注記（要件 G-10）は行 I4a（§4.6 の「副題」「注記」）、プロットの要約をアクセシビリティの API に渡すこと（要件 N-10）は行 W1c、ホストの DPI の変化は行 W1a、ズーム中に新しいラベルで確保しないことは行 I1（下の「確保」）

#### 長さの単位

- テーマの長さと文字の大きさ（§4.7）と、`LineLayerSpec.Style` の太さと破線の長さ（行 R4 から 8 区間のすべてとずれ。`MiterLimit` は太さとの比なので掛けない）は DIP（1/96 インチ）で、`HeadlessRenderer.Scale`（§7.5、以下 s）を掛けて物理画素にする（§5.1 の「DPI を掛けるのは呼び出し側」）
- 余白・間隔・目盛りの長さ・見本の長さは、掛けた後に ⌊v · s + 0.5⌋ で整数の画素にする（v · s ≥ 0 なので、ちょうど半分は切り上げ）。以下、余白 P = ⌊`Padding` · s + 0.5⌋、間隔 G = ⌊`Spacing` · s + 0.5⌋、目盛りの長さ T = ⌊`TickLength` · s + 0.5⌋。線の太さと文字の大きさは丸めない
- 文字のスタイルは `TextStyle(Foreground, 大きさ · s, FontFamily, Normal, 揃え, 揃え, 回転, Locale)`（§5.6）。1 行の高さ h(大きさ) は、そのスタイルで "0" を `TextEngine.Measure` で測った `Height` である（行の高さはフォントの値で、文字によらない）

#### 配置

図全体の矩形から、タイトル → 凡例 → 軸 → パネルの順に場所を決める。帯の中の文字の寸法（測った高さと幅）は ⌈⌉ で整数の画素に上げてから足すので、パネルの辺は整数の画素に乗る。

1. 図の矩形 F は、描画先を四方とも P だけ内側に縮めたもの
2. **タイトル**: `PlotSpec.Title` が null でも空でもなければ、F の上に「タイトルを `TitleSize` で測った高さ + G」を取る
   - **副題**（行 I4a、Issue #382 の決定 2・14。下の注記とともに、タイトルの帯に続けて取る）: `PlotSpec.Subtitle` が null でも空でもなければ、タイトルの帯の下に「副題を `SubtitleSize` で測った高さ + G」を足す。文字はタイトルと同じ横の位置（ggplot2 4.0.3 の `labs` の `subtitle` は「タイトルの下」）
   - **注記**（行 I4a。タイトルの項の中に書くが、取るのは F の下の帯で、凡例と軸の帯より先）: `PlotSpec.Caption` が null でも空でもなければ、F の下に「注記を `CaptionSize` で測った高さ + G」を、ほかの帯より先に取る（凡例も含めた全体の下）。文字は F の右端に右をそろえる（`labs` の `caption` は「既定でプロットの右下」）。色はどちらも `Foreground`。図ではプロットごとのセルの中で同じに取る
3. **凡例**: `Label` が null でも空でもないレイヤー（image の層を除く。行 G9、§4.1）があれば、F の右に「凡例の幅 + G」を取る。凡例の幅 = 見本の長さ（⌊`LegendSwatch` · s + 0.5⌋）+ G + ラベルを `LegendSize` で測った幅の最大。行 R3f から、形の凡例と大きさの凡例（下の「形と大きさの凡例」）があるときも帯を取り、その行とタイトルの幅も最大に入れる。大きさの凡例の見本の長さは、max(見本の長さ, 最大の円の直径) である
   - **行 G7c**（Issue #168）: 色のスケールを使う層があれば、凡例に色の項を足す（下の「色の凡例」）。ordinal なら、カテゴリ名の行を層のラベルの行の後に続け、ラベルの幅の最大にカテゴリ名とスケールのタイトルを含める。連続ならカラーバーで、その幅（太さ + T + G + 目盛りのラベルの幅の最大、タイトルがあればその幅との大きい方）と、上の幅の大きい方を凡例の幅にする。カラーバーの長さはパネルの高さで決まり（下）、パネルの高さは 4 の x の帯の高さで決まる。x の帯の高さは目盛りによらないので、ここで 4 を先に求め、カラーバーの目盛りを選んでから凡例の幅を決める
4. **x の帯**（`ShowAxes` が真のとき）: F の下に「T + G + h(`TickLabelSize`)」と、x の軸のタイトルがあれば「+ G + h(`AxisTitleSize`)」を取る。x の帯の高さは目盛りによらない
5. パネルの高さ H = F の高さ − タイトルの帯 − x の帯。**y の目盛り**を、軸の長さ H で選ぶ（下の「目盛りの選び方」）
6. **y の帯**（`ShowAxes` が真のとき）: F の左に「T + G + 選んだ y の目盛りのラベルの幅の最大」と、y の軸のタイトルがあれば「+ G + h(`AxisTitleSize`)」を取る
   - **flip（行 G10、Issue #136）**: 左の帯は x のデータの軸、下の帯は y のデータの軸になる。目盛りを選ぶ順は「左の軸を先に」のままで、flip では x の目盛りを H で先に選び、そのラベルの幅が W を決め、y の目盛りを W で選ぶ。目標の間隔とラベルの大きさは軸の向きに付いたままで、x は `TickSpacingY` とラベルの高さ、y は `TickSpacingX` とラベルの幅で選ぶ（Issue #140 で決めた。既定の 100 と 60 は横に長いラベルと 1 行の高さに合わせた値なので、flip しても画面の密度が変わらない）。軸のタイトルは、左（x、回転）と下（y）。グリッドの線も向きを入れ替える
7. パネルの幅 W = F の幅 − y の帯 − 凡例の帯。**x の目盛り**を、軸の長さ W で選ぶ
8. W か H が 1 未満なら、背景だけを描き、データも軸も描かない。例外にしない。ホストがウィンドウを小さくしただけで投げないためである（Issue #111）

- y を先に選ぶのは、y のラベルの幅が x の軸の長さを決め、x のラベルの高さは目盛りによらないからである。目盛りは 1 回ずつ選び、選び直さない
- **端のラベル**（行 G3b、Issue #176）: 目盛りのラベルは目盛りの中心に置き、その箱が図の矩形 F の端を越えるときだけ、越えない所まで内側へ寄せる。下の軸は左右の端、左の軸は上下の端で寄せる。flip では画面の向きで決め（左の軸が x でも上下の端）、polar の軸には当てない（下の「polar の軸」）。目盛りの線とグリッドは目盛りの位置のままで、帯の幅（配置の 1〜8）は変えない。寄せるのはラベルの箱の位置だけである
  - **寄せ方**: 軸に沿った箱の範囲 [p − e / 2, p + e / 2]（p は目盛りの画素、e はラベルの軸に沿った大きさ: 下の軸は測った幅、左の軸は h(`TickLabelSize`)）を、F の範囲 [F の始まり, F の終わり] に収まるよう、越えた分だけずらす。e が F より大きいときは、軸の低い端（画素 0 の側。reverse なら右か上）の F の端にそろえる。寄せたラベルは寄せた位置に画素へ丸めずに置き、寄せないラベルは今までどおり画素に丸めた目盛りの位置に置く。丸めた目盛りの位置に寄せる量を足すと、丸めた分（最大 0.5 画素）だけ F を越えるからである（PR #181）。下の軸の F の範囲は描画先の左右から P を除いたもの、左の軸は上下から P を除いたもの（タイトルの帯は F の中なので、タイトルの下に寄せない）
  - **選ぶ段が知る余白**: 寄せた後の箱で重なりを測るには、軸の始まりの前と終わりの後の、F までの余白（画素）が要る。下の軸では左が y の帯、右が凡例の帯（なければ 0）、左の軸では上がタイトルの帯、下が x の帯で、どれも各軸の目盛りを選ぶ段（配置の 5 と 7）より前に決まっている。配置の順は変わらない（PR #177 のレビュー）
  - **F を限りにした帰結**: タイトルのない左の軸の一番上のラベルと、凡例のない下の軸の最後のラベルは、目盛りが軸の端にあれば、描画先では切れていなくても（P = 10 は h / 2 より大きい）箱が F を越える分だけふだんから寄る。左の軸の一番上のラベルは h / 2（`TickLabelSize` 12 で約 6〜7 画素）下へ寄り、上端が目盛りにそろう。タイトル・凡例・帯がすべて F の中という配置の約束に、ラベルも合わせるためである（オーナーの決定、PR #177 のレビュー）
  - **polar の軸**: 半径の軸にも角度の軸にも当てない（余白を限りなく大きいとする）。角度の軸のラベルは円の外の帯に置く（下の polar の 5）。半径の軸に当てても寄る量はいつも 0 である。一番上のラベルは円の上端にあり、その上に theta のラベルの帯 Θ ≥ T + G + h があるので F を越えず、下の端は円の中心である（PR #181 のレビュー）
  - **カラーバーの目盛りのラベル**: 寄せない。行 G3b の範囲は軸で、カラーバーは凡例の一部（行 G7c）である。プロットのタイトルも凡例のタイトルもないと、一番上のラベルが F の上端を h / 2 越えるが、P = 10 は h / 2 より大きいので描画先では切れない（PR #181 のレビュー）
  - **理由**: はみ出す分を帯に取ると、帯の幅がパネルの幅を変え、パネルの幅が目盛りを変えるので、目盛りを 2 度選ぶことになる。はみ出すラベルを隠すと、端の目盛りの値が読めなくなる。Vega-Lite は量と時刻の x 軸で端のラベルを軸の端にそろえる（`src/compile/axis/properties.ts` の `defaultLabelFlush`）が、そろえるのは F を越えるときだけにして、今の画像を変えない（`design-decisions.md`）
  - 行 G3b より前は、x の最後のラベルが F の右へはみ出す分を取らず（描画先が切る）、最初のラベルが y の帯より左へはみ出す分も取らずに、描画先の左端で切れていた（PR #164 のレビュー。band の軸の長い名前で目立った）
- **polar（行 G11、Issue #145）**: 帯とパネルは次の順に決める。半径の軸が左、theta の軸が円の周りで、theta のラベルの帯は円の外に取る
  1. 下の帯（`ShowAxes` が真のとき）は、theta の軸のタイトルがあれば「G + h(`AxisTitleSize`)」だけ（目盛りのラベルは円の周りに置く）。H = F の高さ − タイトルの帯 − 下の帯
  2. theta のラベルの仮の帯 Θ0 = T + G + h(`TickLabelSize`) + G とし、仮の外側の半径 Rh = ⌊H / 2⌋ − Θ0 で、**半径の目盛り**を、長さ Rh − ⌊`InnerRadius` · Rh⌋ と `TickSpacingY` で選ぶ
  3. 左の帯は cartesian の y の帯と同じ（T + G + 半径のラベルの幅の最大、タイトルがあれば + G + h(`AxisTitleSize`)）。W = F の幅 − 左の帯 − 凡例の帯
  4. 仮の外側の半径 Rw = ⌊min(W, H) / 2⌋ − Θ0 で、**theta の目盛り**を、長さ ⌈2π Rw⌉ と `TickSpacingX` で選ぶ。ラベルの大きさは測った幅。目盛りの点数の重なりの値（下）の d は、外周 ⌈2π Rw⌉ に沿った目盛りの間から、隣り合う 2 つのラベルの外周に沿った大きさの半分ずつを引いたもので、ラベルの外周に沿った大きさは幅と高さの大きい方とする（ラベルは角度によって幅か高さが外周に沿うので、大きい方ならどの角度でも重なりを見落とさない）。最後と最初のラベルの間も測る（一周の端で最後のラベルを描かないときは除く）
  5. theta のラベルの帯 Θ = T + G + max(⌈theta のラベルの幅の最大⌉, ⌈h(`TickLabelSize`)⌉) + G。最後の G は、9 時のラベルと半径の軸の間を空ける（ないと、9 時のラベルが半径の軸の一番下の目盛りに接し、「0 ⊢7500000」が「−7500000」と読めた。行 G11 の実装の PR）。`ShowAxes` が偽なら Θ0 と Θ は 0。外側の半径 R = ⌊min(W, H) / 2⌋ − Θ、円の中心はパネルの中央（Left + W / 2, Top + H / 2）。目盛りは仮の長さで 1 回ずつ選び、選び直さない（cartesian と同じ）。R − ⌊`InnerRadius` · R⌋ が 1 未満なら、8 と同じく背景だけを描く
  - **描き方**: グリッドは、半径の目盛りの同心円（§4.4 の小片に分けた折れ線）と、theta の目盛りの放射線（内側の半径から R まで）。theta の軸の線は外周の円で、目盛りは外周から外へ T の放射線、ラベルは中心から R + T + G の点に、ラベルの箱の中心を (sin θ · 幅 / 2, −cos θ · 高さ / 2) だけ外へずらして置く（12 時のラベルは上、3 時は右に寄る）。半径の軸は、円の左に、x = 中心 − R − Θ（theta のラベルの帯の外）の縦の線を、円の中心の高さから外周の高さまで引き、目盛りとラベルはその線の左に cartesian の y の軸と同じ形で置く。R + Θ ≤ W / 2 なので、この線はパネルの左の辺かその右にあり、ラベルは 3 の左の帯の中かその右に収まる。軸のタイトルは theta が下、半径が左（回転）。線を画素に合わせる規則は、縦と横の線（半径の軸と目盛り）にだけ当て、円と放射線には当てない
  - **一周の端**: 最後の theta の目盛りが最初の目盛りから外周で 1 画素以内に来たら（domain の両端が同じ角度に来る一周）、最後の目盛りのラベルと放射線を描かない
- **上と右の軸（行 G6a、Issue #230）**: 下と左の軸と同じ帯を、上と右にも取る。どの側に何の軸が来るかは、スケールの `Side`、二次のスケール、変換の軸で決まる（§4.1 の「行 G6a の軸」。flip では向きが入れ替わる）。配置の順は次のとおりで、目盛りは 1 回ずつ選ぶ
  1. 上の帯: 上に軸があれば、タイトルの帯の下に「T + G + h(`TickLabelSize`)」と、その軸のタイトルがあれば「+ G + h(`AxisTitleSize`)」を取る（下の帯の鏡）。下の帯は、下に軸があるときだけ取る（4 と同じ）
  2. H = F の高さ − タイトルの帯 − 上の帯 − 下の帯。左と右の軸の目盛りを、どちらも軸の長さ H で選ぶ（左を先に）
  3. 左の帯と右の帯（右の帯は凡例の帯の内側）は、6 と同じ式で、それぞれの側の軸のラベルの幅で決める。W = F の幅 − 左の帯 − 右の帯 − 凡例の帯。上と下の軸の目盛りを、どちらも W で選ぶ
  4. 端のラベル（行 G3b）は、上の軸を下の軸と、右の軸を左の軸と同じ規則で寄せる。右の軸の上下の余白は左の軸と同じ（タイトルの帯と下の帯、上の帯）、上の軸の左右の余白は下の軸と同じ（左の帯と、右の帯と凡例の帯の和）
  - **描き方**: 上の軸の線の中心はパネルの上の辺 − w / 2（下の軸の鏡）で、目盛りは外（上）へ、ラベルは下をパネルの上 − T − G にそろえる。右の軸の線の中心はパネルの右の辺 + w / 2 で、目盛りは外（右）へ、ラベルは左をパネルの右 + T + G に、縦の真ん中を目盛りにそろえる（`Left`・`Middle`）。上の軸のタイトルは、上をタイトルの帯の下（なければ F の上）にそろえる。右の軸のタイトルは `Clockwise90` で回して上から下へ読む向きにし、右を凡例の帯の左（なければ F の右）にそろえる（ggplot2 の `axis.title.y.right` の `angle = -90`、`R/theme-defaults.R`）。軸の線を画素に合わせる規則は下と左と同じ
  - **凡例**: 右の帯の外に置く（x = パネルの右 + 右の帯 + G）。右の軸がなければ今までと同じ
- **ファセットの配置（行 G6b、Issue #238）**: パネルを r 行 c 列の格子に置く。プロットのタイトル・凡例・軸のタイトルは図に 1 つで、目盛りの帯と見出しの帯をパネルの格子の中に取る
  1. タイトルの帯は 1 パネルと同じ。軸のタイトルの帯（下の x、左の y、行 G6a の上と右）は図の外側に 1 つずつで、帯の幅は「G + h(`AxisTitleSize`)」
  2. **見出しの帯**: wrap は各行の上に「h(`AxisTitleSize`) + G」。grid は、上に列の見出しの帯を 1 つ、右に行の見出しの帯（幅は同じ式で、文字は `Clockwise90` で回す）を 1 つ。上に軸があるパネルでは、見出しをパネルの隣に、軸の帯をその外に置く（ggplot2 の既定の `strip.placement = "inside"`）
  3. **x の帯**: x が共有なら、目盛りの帯を格子の下に 1 つ（行 G6a の上の軸があれば、格子の上にも 1 つ）。x が free なら、各行の下に同じ高さの帯を 1 つずつ（上の軸があれば、各行の上にも）。どちらも高さは目盛りによらない（T + G + h(`TickLabelSize`)）
  4. パネルの高さ Hp = ⌊(残りの高さ − 帯と見出しの帯の和 − (r − 1) · G) / r⌋。y の目盛りを、共有なら長さ Hp で 1 回、free ならパネルごとに長さ Hp で選ぶ。続けて、凡例の帯を 1 パネルと同じ式で求める。カラーバー（行 G7c）の長さは、1 パネルの H の代わりに格子の全体の高さ r · Hp + (r − 1) · G から取る（帯の高さは目盛りによらないので、Hp は凡例の前に決まる）
  5. **y の帯**: y が共有なら、ラベルの幅の最大で、格子の左に 1 つ（行 G6a の右の軸があれば、格子の右にも 1 つ）。y が free なら、列ごとに、その列のパネルのラベルの幅の最大の帯を、各列の左に 1 つずつ（右の軸があれば、各列の右にも）（ggplot2 もパネルの大きさをそろえる）
  6. パネルの幅 Wp = ⌊(残りの幅 − 帯と見出しの帯の和 − (c − 1) · G) / c⌋。x の目盛りを、共有なら長さ Wp で 1 回、free ならパネルごとに選ぶ。⌊⌋ で余った画素は、格子の右と下に残す
  7. Wp か Hp が 1 未満なら、背景だけを描く（1 パネルの 8 と同じ）
  - **polar のファセット**: 見出しと軸のタイトルとパネルの格子は直交座標と同じに置き、x と y の目盛りの帯の代わりに、半径のラベルの帯を列の左に取る（共有の半径なら左の列だけ、free なら各列）。各パネルに、1 つの polar の図と同じ手順（§4.6 の polar の 2〜5）で円を置く。角度の軸は、どのパネルにも描く
- **図の配置（行 G6c、Issue #254）**: 図の `Theme` の余白 Pf = ⌊`Padding` · s + 0.5⌋ とセルの間 S = ⌊`Spacing` · s + 0.5⌋ で、
  1. 図のタイトルの帯は、1 枚の図のタイトルの帯と同じ式（h(`TitleSize`) + G、G は図の `Theme` の間隔）。タイトルは図の上 Pf に、セルの範囲の横の中央に置く
  2. セルの範囲は、描画先から上下左右の Pf とタイトルの帯を除いた矩形。r 行 c 列（concat は ⌈n / c⌉ 行、c は `Columns` とプロットの数の小さい方、null なら n）のセルの幅 Wc = ⌊(範囲の幅 − (c − 1) · S) / c⌋、高さ Hc = ⌊(範囲の高さ − (r − 1) · S) / r⌋。⌊⌋ で余った画素は、範囲の右と下に残す
  3. 行 i 列 j のセルの左上は（範囲の左 + j · (Wc + S)、範囲の上 + i · (Hc + S)）。`RowSpan` a 行 `ColumnSpan` b 列のセルは、幅 b · Wc + (b − 1) · S、高さ a · Hc + (a − 1) · S
  4. 各プロットは、自分のセルの矩形を描画先の全体の代わりにして、1 枚の図の配置（上の 1〜8、ファセットならファセットの配置）をする: 図の矩形 F はセルの矩形から自分の `Padding` を除いたもの、端のラベルを寄せる限りもその F。描画先の左上がセルの左上に動くだけで、ほかの値は同じ大きさの描画先に 1 枚で描いたときと同じ
  5. Wc か Hc が 1 未満なら、図の背景だけを描く。セルの中でプロットが小さすぎる（1 枚の図の 8）なら、そのセルの背景だけを描く
  - **背景**: 描画先は図の `Theme.Background` で塗り、各セルの矩形はそのプロットの `Theme.Background` で塗る（明るい図に暗いテーマのプロットを置ける）。grid のどのセルにも当たらない所と、セルの間の S は、図の背景のまま
  - **軸を描くパネル**: 共有の向きは、外側のパネルにだけ軸（線・目盛り・ラベル）を描く。x は各列の一番下のパネル（wrap の欠けた最後の行では、下にパネルのない上の行のパネルにも描く。ggplot2 の `axes = "margins"` と同じ）、y は左の列のパネル（右の軸は右の列）。free の向きは、どのパネルにも描く。グリッドは、どのパネルにもそのパネルの目盛りで引く
  - **端のラベル**（行 G3b）: 図の端に面した軸の端は、今までどおり図の矩形 F まで寄せる。ただし共有の軸を 2 つ以上の列（行）に描くときは、1 組の目盛りをどの列（行）でも使うので、両端とも G / 2 で寄せる（左端の列の左の端も G / 2。PR #247 のレビュー）。隣にパネルがある軸の端（共有の x の内側の列の左右の端、共有の y の内側の行の上下の端、free の軸、wrap の欠けた行の上のパネルの x など）は、余白を隙間の半分 G / 2 とし、端のラベルを同じ寄せ方で「パネルの端 + G / 2」に収める。隣のパネルのラベルとは会わず、目盛りを選ぶ段が知る余白（行 G3b）にもこの G / 2 を渡すので、重なりの計算はそのまま使える
  - **見出しの文字**: カテゴリ名を `AxisTitleSize` と `Foreground` で、wrap と grid の列はパネルの中央に横の真ん中を、パネルの上 G に下端をそろえ（見出しの帯の h(`AxisTitleSize`) の部分。下の G はパネルとの隙間）、grid の行は帯の外の端に回した文字の上をそろえ、パネルの縦の中央に置く（Vega-Lite の header と同じく文字だけで、ggplot2 の灰色の箱は描かない。`design-decisions.md`）
- `ShowAxes` が偽なら軸の帯（4 と 6、行 G6a からは上と右も含めた 4 つ）は 0 で、目盛りのラベルを描かない。`ShowAxes` か `ShowGrid` が真なら目盛りを選ぶ（ラベルは描かなくても、重なりを測るために書いて測る）。両方が偽なら目盛りを選ばない

#### 描く順

`Render(PlotSpec)`（§7.5）は、1 つの `RenderList` に次の順に記録して描く（後の命令が上に乗る、§5.1）。

1. 描画先の全体を `Background` で `Clear` する（§5.2）
2. パネルを `PanelBackground` の `DrawRect`（§5.1）で塗る
3. **グリッド**（`ShowGrid`）: 目盛りの位置で、パネルを横切る線（`GridColor`、太さ `GridWidth` · s）。パネルで切り抜く
4. **データ**: パネルで切り抜き、レイヤーの順に（§4.8 の「描く」）
5. **軸の線と目盛り**（`ShowAxes`、`AxisColor`）: 軸の線は太さ `AxisWidth` · s で、その丸めた太さを w とすると、x の軸の線の中心は p = パネルの下の辺 + w / 2、y の軸の線の中心は p = パネルの左の辺 − w / 2 に置き、下の「線の画素への合わせ方」を当てる。w が奇数なら中心は 辺 + ⌊w / 2⌋ + 0.5（y は 辺 − ⌊w / 2⌋ − 0.5）、偶数なら 辺 ± w / 2 で、どちらも線の内側の縁がパネルの辺に接し、データの画素に重ならない。目盛りは太さ `TickWidth` · s で、軸の線の中心から外へ、丸い端を含めた外の端がパネルの辺から T の位置に来るように描く（x なら線分は軸の線の中心から 辺 + T − 太さ / 2 まで。それが中心より内なら長さ 0 の点）。目盛りの軸の線に重なる分は、軸の線の中にある
6. **目盛りのラベル**（`ShowAxes`）: x は目盛りの位置を中心に、上をパネルの下 + T + G にそろえ、y は右をパネルの左 − T − G に、縦の真ん中を目盛りの位置にそろえる。大きさは `TickLabelSize`
7. **軸のタイトル**（`ShowAxes`、`AxisTitleSize`）: x はパネルの中央を中心に、下を F の下にそろえる。y は `CounterClockwise90` で回し、左を F の左に、縦の真ん中をパネルの中央にそろえる（回すと文字の上が左を向く。§5.6）
8. **タイトル**: パネルの中央を中心に、上を F の上にそろえる。大きさは `TitleSize`
   - 6〜8 の置き方: `TextStyle` の横の揃えは行の束の中で行ごとに当たり、束の左の辺はいつも `Position` の x にある（§5.6）。そのため、中心にそろえる文字は `Position` の x を「中心 − 測った幅 / 2」に、右をそろえる文字は「右 − 測った幅」にして `Left` で記録する。縦は `Top`・`Middle`・`Bottom` が束に当たるので、そのまま使う。y の軸のタイトルは、回す前の束の上を `Position` に置く `Top` で、`Position` を (F の左, パネルの中央 + 測った幅 / 2) にする
9. **凡例**: x = パネルの右 + G から、パネルの上から 1 行ずつ。行の高さ = max(h(`LegendSize`), 見本の太さ)。各行に、そのレイヤーの `Style`（色・太さと破線を s 倍）で長さが見本の長さの水平の線を行の中央の高さに描き、見本の右 G に、ラベルを `Left`・`Middle` で描く。パネルの高さを超える行も描き、描画先が切る

**色の凡例**（行 G7c、Issue #168）: 層のラベルの行の後に、上から続けて置く。

- **分けた層**: `ColorBy` か `FillBy` にカテゴリの列を持つ層は、層の `Label` の行を出さず、代わりに色の項がカテゴリごとの行を出す（Vega-Lite の色の凡例と同じく、スケールに 1 つ）。スケールのタイトルがあれば最初の行に `LegendSize` で書き、続けてカテゴリの番号の順に、見本とカテゴリ名の行を置く。見本は、そのスケールを使う最初の層の Geom の見本（§5.5.3。塗りなら正方形、線なら線）を、カテゴリの色で描く。256 カテゴリなら 256 行になり、パネルを超える行は描画先が切る（層のラベルと同じ）
- **カラーバー**: sequential と diverging は、縦の帯 1 本。行 G9 から、数のラスタの層もこのカラーバーを出す（数の色の層と `ScaleColor` を共有する。RGBA の画像の層は色の項を出さない）。太さ B = ⌊`ColorBarThickness` · s + 0.5⌋、長さ Lc = パネルの高さ H を [⌊`ColorBarLength` · s / 2 + 0.5⌋, ⌊`ColorBarLength` · s + 0.5⌋] に収めた値（既定で 100〜200、Vega の `gradientThickness` 16・`gradientLength` 200 と Vega-Lite の縦の帯の 100〜200）。タイトルがあれば上に `LegendSize` の 1 行を置き、その下に帯を置く。帯は、長さの画素の行ごとに 1 本の矩形（行の中心の t で写した色、下が domain の下端。`Reverse` でも帯の向きは同じで、色の並びが逆になる）を `DrawRect` で記録し、Lc 本（200 以下）で済む。新しい描画の命令は要らない
- **カラーバーの目盛り**: 凡例の一部なので、`ShowAxes` と `ShowGrid` が偽でも選んで描く（行 G7c の実装）。帯の長さ Lc を軸の長さとし、位置の軸と同じ選び方（拡張アルゴリズム、time なら日時の目盛り、`TickSpacingY`、書式は中のスケールの `TickFormat`）で選ぶ。目盛りは帯の右に長さ T の線、ラベルはその右 G に `Left`・`Middle`。線とラベルの色は軸と同じ（`AxisColor`・`Foreground`）。`Nice` が真なら、選んだ目盛りで domain を広げる（位置の軸の nice と同じ規則）

**形と大きさの凡例**（行 R3f、Issue #448）: 色の凡例の後に、上から続けて置く。

- **形の凡例**: `ShapeBy` を持つ層があれば、スケールに 1 つ出す。スケールのタイトルがあれば最初の行に書き、続けてカテゴリの番号の順に、そのカテゴリの形の印とカテゴリ名の行を置く。印の色はテーマの `Foreground`、直径は、`ShapeBy` を持つ最初の層の `Size` に倍率 s を掛けた値（行の高さまで。層の見本と同じ、§5.5.2）である
- **同じ列の色と形**: `ColorBy` のカテゴリの列と `ShapeBy` の列が同じ列なら、形の凡例を出さず、色の凡例の各行の見本を、そのカテゴリの形で描く（ggplot2 が同じ変数の凡例を 1 つにまとめるのと同じ）。同じかどうかは、列の参照で決める（名前の並びが同じでも、別の列なら別の凡例）。色のスケールを使う最初の層が point でなければ、見本はその層の Geom のままで、形の凡例を別に出す
- **大きさの凡例**: `SizeBy` を持つ層があれば、スケールに 1 つ出す。タイトルは中のスケールの `Title`。値は、domain を長さ 160 DIP の軸として、位置の軸と同じ選び方（拡張アルゴリズム、書式は中のスケールの `TickFormat`）で、目盛りの間隔の目標 40 DIP（約 4 個）で選び、domain の中の 3〜5 個を使う（5 個を超えたら、両端を含めて等しい間隔で 5 個を取る）。domain の中が 3 個より少なければ、間隔の目標を 20 DIP、10 DIP と狭めて選び直す。それでも少なければ、選べた分だけを使う。domain の幅が 0 なら、その値の 1 行だけにする（ラベルは "G6"・インバリアントカルチャ）。どの値も目盛りの選び方から出るので、ラベルは軸のラベルと同じ書式になる（行 R3f の実装、Issue #456）。各行に、その値の直径の円と値のラベルを置く。行の高さは max(h(`LegendSize`), その円の直径)、円の中心は、見本の列の幅（最大の直径）の中央にそろえる。円の直径に上限は置かない: 大きさの凡例は、その値の点が画面で持つ大きさを見せるもので、縮めると読めなくなる（層の見本の「行の高さまで」は、大きさを見せない見本だからである）。`WithRange` で大きな範囲（512 DIP まで）を与えると凡例がパネルより大きくなり、はみ出す分は描画先が切る（ほかの凡例の行と同じ）。円の色はテーマの `Foreground`。数の `ColorBy` が同じ列なら、円をその値の色で塗る（カラーバーは残す。連続の色は帯で読むため）
- **記録の量**: 色の項は、カテゴリの行（256 以下）か帯の矩形（200 以下）と目盛りで、データの量によらない

- **線の画素への合わせ方**: グリッドと目盛りの位置（写した値 p）と軸の線の中心（上の 5 の p）は、太さを丸めた w = ⌊太さ · s + 0.5⌋ が奇数なら ⌊p⌋ + 0.5、偶数なら ⌊p + 0.5⌋ に置く。1 画素の線が 2 列にまたがってにじまないようにするためで、パネルの矩形の端（整数の画素）と同じ規則で画素に乗る。太さそのものは丸めない。データの線は丸めない（§3.6 の写し方のまま）
- 線は §5.1 の折れ線（端は丸）で、文字は `DrawText` である。グリッドと目盛りは目盛りの数だけ、ラベルは目盛りの数だけ記録するので、記録の量は画素と目盛りの数で決まり、データの点数によらない（不変条件 2）

#### 目盛りの選び方

共通の量: 軸の長さ L（W か H、画素）、目標の密度 ρt = 1 / (`TickSpacingX` か `TickSpacingY` · s)（画素あたりのラベルの数。`TickSpacingX` は下の横の軸、`TickSpacingY` は左の縦の軸に当て、flip でも画面の向きで決める）、em = `TickLabelSize` · s、ラベルの軸に沿った大きさ（下の横の軸はラベルを測った幅、左の縦の軸は h(`TickLabelSize`)）。ラベルは下の「書式」で書き、`TextEngine.Measure` で測る（整形のキャッシュ、§5.6）。

- **重なりの値**: 隣り合うラベルの、軸に沿った間 d（画素）ごとに、d ≥ 1.5 em なら 1、0 < d < 1.5 em なら 2 − 1.5 em / d、d ≤ 0 なら −∞ とし、その最小を取る（Talbot ら 2010 §4.4.4。目盛りが 1 つなら 1）。d は、上の「端のラベル」で F の内に寄せた後の箱の間で測る（行 G3b）。寄せたせいで隣と近づく候補は、重なりの値が下がり、選ばれにくくなるか −∞ で外れる。band の軸の k（下の「カテゴリの軸」）も、寄せた後の箱で重なりを判定する
- **カテゴリの軸**（行 G7b、Issue #159）: band のスケールの軸は、拡張アルゴリズムを使わない。目盛りはカテゴリごとに band の真ん中に 1 本、ラベルはカテゴリの名前（書式はない）。ラベルの大きさは、下の軸で測った幅、左の軸で行の高さ（連続の軸と同じ）。番号が k の倍数のカテゴリだけにラベルを出し、k は、出すラベルの隣り合う 2 つの間 d（重なりの値（上）の d）がどれも 0.5 em 以上になる自然数を、次の手順で選ぶ。0.5 em の下限は、間が 0 に近いラベルが接して並ぶのを避けるためである（PR #164 のレビュー、オーナーの決定。連続の軸は読みやすさの重みで間を取るが、band の軸は重みを持たない）。測る数は、出すラベルの数で抑える（PR #160 のレビュー）: e を測らずに分かるラベルの大きさの下限（左の軸では行の高さ、下の軸では 1 画素）、w₀ を最初のカテゴリのラベルの大きさ、g = 0.5 em として、k は k₀ = max(1, ⌈(e + g) / step⌉, ⌈((w₀ + e) / 2 + g + s₀) / step⌉) から始める（どの 2 つのラベルも、最初のラベルとその隣も、g 離れるのに要る最小）。s₀ は最初のラベルを F の内へ寄せる量（上の「端のラベル」、行 G3b）で、寄せると隣との間がその分だけ狭まる。各 k で、出すラベルを番号の順に測り、隣との間が g 未満の最初の組（大きさ a と b）で打ち切って、k を max(k + 1, ⌈((a + b) / 2 + g + s) / step⌉)（その組の大きさのラベルが g 離れる最小。s はその組の端のラベルを寄せる量で、端のラベルを含まなければ 0。最後に出すラベルの寄せる量は k で変わるが、出すラベルを測る途中で分かる）にする。k を 1 ずつ増やすと、1e5 カテゴリで k₀ ≈ 170 から要る数千の k まで、打ち切った k ごとに少なくとも 2 個を測り、整形のキャッシュを超える（行 G7b の実装）。選んだ k では出すラベルが g 以上離れ、k は最も大きい 2 つのラベルが g 離れる k 以下だが、間が g 以上になる最小とは限らない（跳ばした k で、別の組が離れていた場合）。打ち切らなかった k で測ったのは、出すラベル（隣と g 以上離れるので、軸の長さ / (e + g) + 1 個以下）だけである。測る数は「打ち切った k ごとに、打ち切るまでに測った出すラベルの数 + 打ち切らなかった k の出すラベルの数」で（PR #164 のレビュー）、どの項も出すラベルの数以下である。近すぎる組が最初の 2 つなら、打ち切った k ごとに 2 個になる。後ろに長い名前があると、打ち切るまでに測る数は 2 個より多い。行 G3b からは、端のラベルが寄るので、名前の長さが揃っていても最後の組で打ち切ることがあり、そのときはその k で出すラベルをすべて測っている（PR #181 のレビュー）。整形のキャッシュ（§5.6）に収まり、同じ仕様の描き直しで確保しない。目盛りとグリッドの線も、ラベルを出すカテゴリだけに引く（カテゴリが画素より多くても、線の数が画素で抑えられる）。nice はない。`Reverse` なら番号の順を逆に置く。配置の手順（§4.6 の 5〜7、flip と polar を含む）は連続の軸と同じで、選ぶ段だけが替わる

**linear・pow・sqrt・transform**: Talbot・Lin・Hanrahan「An Extension of Wilkinson's Algorithm for Positioning Tick Labels on Axes」（InfoVis 2010、Tableau の掲げる版 2010 年 10 月 27 日更新、§3〜§5）の拡張アルゴリズムを、データの単位の範囲 [dmin, dmax] に当てる。linear は domain、pow・sqrt・transform は domain の両端を `Inverse` で戻した値である。目盛りの画素の位置は、スケールの写像（`Forward` と §4.2 の画素への写し方）で求める。

- 刻みの候補は Q = [1, 5, 2, 2.5, 4, 3]（§3.2）。Q の i 番目（1 から）の q と、飛ばす数 j（1 以上）と、10 の冪 z から、刻み lstep = q · j · 10^z、目盛り lmin + n · lstep（n = 0 … k − 1）、lmax = lmin + (k − 1) · lstep を作る
- 点数 = 0.25 · simplicity + 0.2 · coverage + 0.5 · density + 0.05 · legibility（§4 の本文の重み。§5 の疑似コードは w = [0.2, 0.25, 0.5, 0.05] で最初の 2 つが入れ替わっており、論文はその違いに触れない。本文の値を使う）
  - simplicity = 1 − (i − 1) / (|Q| − 1) − j + v。v は目盛りに 0 が入れば 1、入らなければ 0（§4.1）
  - coverage = 1 − ½ · ((dmax − lmax)² + (dmin − lmin)²) / (0.1 · (dmax − dmin))²（§4.2）。計算は差を 0.1 · (dmax − dmin) で割ってから二乗する。先に二乗すると、1e±300 の範囲で桁があふれて 0 か ∞ になる
  - density = 2 − max(ρ / ρt, ρt / ρ)（§4.3）。ρ = (k − 1) / (lmin から lmax までの画素の長さ)。論文は、端のラベルがデータの外なら「ラベルの数 / 軸の長さ」、内なら「ラベルの範囲が軸より短いので密度は高くなる」とだけ書き（§4.3、p. 4）、内のときの式を書かないので、この ρ は HyperPlot の定め方である。論文の入力は ρt で（§5 の疑似コードの見出しは `EXTENDED (dmin, dmax, ρt, Q = {1, 5, 2, 2.5, 4, 3})`、p. 5）、目盛りの目標の数はない（§4.3「ラベルの数を直接は決めない」）。HyperPlot は ρt をテーマの間隔から取り、ρ を画素で測る
  - legibility は上の重なりの値。論文の legibility は書式・文字の大きさ・向き・重なりの 4 項の平均（§4.4）だが、HyperPlot は書式を 1 つに決め（下の「書式」）、大きさと向きを変えないので、重なりの項だけを使う（Issue #111）
- **探し方**: §5 の疑似コード（EXTENDED）のとおり。j = 1, 2, … の中で Q の q を順に、k = 2, 3, …、z = ⌈log10((dmax − dmin) / (k + 1) / (j · q))⌉, … 、start = ⌊dmax / lstep⌋ − (k − 1) から ⌈dmin / lstep⌉ まで 1/j ずつ（lmin = start · lstep）回す。各段で、その段から先で取りうる点数の上限を最良の点数と比べ、下回れば段を抜ける（j と q の段は simplicity の上限、k の段は density の上限、z の段は coverage の上限を使う）。最良の点数は −2 から始める。点数の高い候補が見つかったときだけ、ラベルを書いて測り legibility を求める
  - 上限は次のとおり。simplicity の上限は v = 1 とした値（§5）。density の上限は、k 個のラベルの間が軸の長さに収まる最も疎な場合で、(k − 1) / L ≥ ρt なら 2 − ((k − 1) / L) / ρt、そうでなければ 1。coverage の上限は、ラベルの範囲 r' = (k − 1) · lstep をデータの範囲 r = dmax − dmin の中央に置いた値で、r' ≤ r なら 1、r' > r なら 1 − ¼ · (r' − r)² / (0.1 · r)²。論文は、疑似コードで `simplicitymax`・`densitymax`・`coveragemax` を名前で呼ぶだけで式を載せず、本文で「v = 1 にする」「ラベルの範囲がデータの範囲より広ければ、中央に置けば最大」「density の上限は配置の仕方による」と書く（§5、p. 5）ので、coverage と density の上限の式は HyperPlot が導いた
  - どの候補も最良にならなければ（すべて重なるほど軸が短い）、目盛りを描かない（§5: ラベルが返らなければ表示しない）
- **論文から外れる点**（Issue #111）: 論文は端のラベルがデータの範囲の内にも外にも出てよい形（§3.1）を数えるが、HyperPlot は domain の外の目盛りを描けない。`Nice` が偽なら dmin ≤ lmin かつ lmax ≤ dmax の候補だけを数え、論文の「埋める」条件（§3.1: 範囲の中にもう 1 つ目盛りを足せない。lmin − lstep < dmin かつ lmax + lstep > dmax）も当てる。真なら lmin ≤ dmin かつ dmax ≤ lmax の候補だけを数え、domain を [lmin, lmax] にしたときの画素で重なりと ρ を測る
- **値の作り方**: 10q は整数なので、刻みの 1/j は lstep / j = 10q · 10^(z − 1)、start = a / j（a は整数）と書ける。目盛り n の値は M_n · 10^e（M_n = (a + n · j) · 10q は整数、e = z − 1）で、`double` には |e| ≤ 22 なら M_n · 10^e（e ≥ 0）か M_n / 10^(−e)（e < 0）で直し、ほかは "M_n e e" の文字を解析して直す（10^|e| が `double` で正確でないと、ラベルの値と 1 ulp ずれる）。0.1 刻みの 0.3 が 0.30000000000000004 にならず、書式は M_n と e から正確に書ける

**log**: スケールの空間（log10 した値）の範囲を [a, b] とする。

- b − a < 1（1 桁に満たない）なら、linear の選び方をデータの単位の範囲 [10^a, 10^b] に当てる
- そうでなければ、候補を次の順に試し、最初に当たったものを使う。(1) b − a < 3 なら {1, 2, 5} · 10^k。(2) 10^k で k が j の倍数のもの（j = 1, 2, 3, 5, 10, 20, 30, 50, 100, …）
- 当たる条件は、domain の中の目盛りが 2 つ以上、(目盛りの数 − 1) ≤ L · ρt（平均の間が目標の間隔以上）、重なりの値が −∞ でないこと。j を増やして目盛りが 2 つを下回ったら止め、目盛りを描かない
- 書式に渡す値は 10^k の正確な値（M · 10^e で M ∈ {1, 2, 5}）

**symlog**: domain [dmin, dmax]（データの単位）と C で、目盛りの候補は、domain の中なら 0 と、|値| ≥ C の ±M · 10^k（M と k の取り方は log と同じ順。(1) を使うのは、|値| の桁が両側を合わせて 3 に満たないとき）。0 と 10 の冪を合わせた目盛りが 2 つ未満になる domain（|dmin| と |dmax| がどちらも 10 · C に届かないなど）は、linear の選び方を [dmin, dmax] に当てる

**time**: 暦の刻みの段（細かい順）から選ぶ。

| 単位 | 刻み |
| --- | --- |
| ns・µs・ms | 1・2・5・10・20・50・100・200・500 |
| 秒・分 | 1・5・15・30 |
| 時 | 1・3・6・12 |
| 日 | 1・2・7 |
| 月 | 1・3・6 |
| 年 | 1・2・5 × 10^n（n ≥ 0） |

- 列の単位の 1 より細かい刻みは使わない（`Ticks` なら 100 ns の倍数でない刻み、ms の単位なら µs と ns の刻み）
- **置き方**: 日より細かい刻みは、その日の 0 時からの刻みの倍数。日の 1 と 2 は 0001 年 1 月 1 日からの日数が刻みの倍数の日、7 は月曜（0001 年 1 月 1 日は月曜なので、日数が 7 の倍数の日）。月は (月 − 1) が刻みの倍数の月の 1 日、年は年が刻みの倍数の年の 1 月 1 日。月と年は暦で数える（長さの違う月とうるう年）。`DateTime` の `Kind` は見ない（§4.2）
- **選び方**: 細かい順に、刻みの名目の長さ（日 = 86,400 秒、月 = 365.2425 / 12 日、年 = 365.2425 日）の画素が `TickSpacing` · s 以上で、重なりの値が −∞ でない最初の刻み。domain の中の目盛りが 2 つ未満になったら止め、目盛りを描かない
- **計算**: 列の値 v を、起点（`Epoch`）と合わせて `DateTime` のティック（100 ns）と、ns の単位なら 0〜99 ns の余りに分け（⌊⌋ で。起点より前は負なので、0 へ向かう切り捨てではない）、暦は `DateTime` で、余りと積は `Int128` で計算する。目盛りの値は列の単位で正確で、丸めない。domain が 0001 年 1 月 1 日 0 時〜9999 年 12 月 31 日の終わりの外にかかれば、スケールの単位・起点・domain を書いた `InvalidOperationException` にする（`ShowAxes` と `ShowGrid` が偽なら検査しない）
- d3-time v3.1.0 の `tickIntervals`（`src/ticks.js` 14〜33 行目）は秒 1・5・15・30、分 1・5・15・30、時 1・3・6・12、日 1・2、週 1、月 1・3、年 1 で、目標の数に名目の長さが最も近い段を選ぶ（48 行目）。HyperPlot の段（ns・µs・ms の段、7 日を月曜、月 6、年の 1・2・5 × 10^n）と選び方（目標の間隔を下回らない最も細かい段）は HyperPlot のものである

**nice**（`Nice`）:

- 学習した domain だけに当てる。`WithDomain` で与えた domain は変えない。既定は偽である。d3-scale v4.0.2 の `linear()` も、`nice` を呼ぶまで domain を広げない（`src/linear.js` 60〜70 行目、`nice` は 19〜55 行目）
- linear・pow・sqrt・transform は、上の「論文から外れる点」の真の場合のとおり [lmin, lmax] にする。log・symlog・time は、選んだ候補で、dmin 以下の最大の目盛りと dmax 以上の最小の目盛りまで広げる。このとき候補の当たる条件（目盛りの数・間隔・重なり）は、その候補で広げた domain の画素で測る（linear が [lmin, lmax] の画素で測るのと同じ。広げる前の画素で測ると、広げた後に間が詰まり、重なりうる）
- log・symlog・time で、広げた domain で当たる候補が 1 つもないときは、その軸に nice を当てず、nice なしの規則で選ぶ（domain は学習したまま）。広げると目盛りが増えて目標の間隔を外れ、間を空けると学習した domain の中の目盛りが 2 つを下回る軸（log の 0.3〜3,000 を約 250 画素、間隔 90 画素）で、目盛りが 1 つも出なくなるのを避けるためである（Issue #115 の実装で見つけた、オーナーの決定 2026-10-30）
- 広げるのは学習の特別な場合（§4.2: 値なし、値が 1 つ）と zero の後である。広げた domain は §4.2 の原点と差の組で持つ。time は列の単位で正確に広げる

#### 書式

- **既定**（不変のカルチャ）:
  - **数**（linear・pow・sqrt・transform・log・symlog）: 目盛りの値 M · 10^e から書く。拡張アルゴリズムの目盛りは、軸のすべての目盛りで小数の桁をそろえる（末尾の 0 を除いて要る桁の最大。論文の「0-extended」、§4.4.1）。log と symlog は目盛りごとに要る桁で書く（0.001・0.01・0.1・1）。固定の形が 12 文字を超える目盛りがあれば、その軸のすべてを指数の形（`2.5e-7`、`1e15`、仮数の桁は要る分だけ）で書く。指数は、拡張アルゴリズムの軸では目盛りの絶対値の最大の桁にそろえ、log と symlog の軸では目盛りごとの桁にする（`1e-30`、`1e30`）。負の符号は U+002D、0 は `0`（負の 0 を書かない）
  - **time**: 目盛りごとに、その目盛りが乗る最も粗い暦の境（`boundary`）で書く。年は `yyyy`（`2026`）、月は `yyyy-MM`（`2026-03`）、日は `MM-dd`（`03-15`）、時と分は `HH:mm`（`12:30`）、秒は `HH:mm:ss`（`12:30:15`）、ms は `ss.fff`（`15.250`）、µs は `ss.ffffff`、ns は `ss.fffffffff`。d3-scale v4.0.2 の時間の既定の書式も、目盛りごとに、乗る最も粗い境の書式を選ぶ（`src/time.js` 29〜37 行目）。書式の文字列は HyperPlot のものである。軸の端に日付の別の行は出さない（matplotlib v3.9.2 の `ConciseDateFormatter` は軸の端に日付の「offset」を出す、`lib/matplotlib/dates.py` 626〜635 行目。却下は `design-decisions.md`）
- **利用者の書式**（`TickFormat`）: 64 文字の作業領域に書かせる。偽を返すか、`charsWritten` が 0 から 64 の外なら、スケールの種類と値を書いた `InvalidOperationException`。デリゲートが投げた例外は `Render` からそのまま出る（`IScale` と同じ、§4.2）。呼ぶのは `Render` のスレッドだけで、目盛りを選ぶ間に候補のラベルの数だけ呼ぶ。0 文字は空のラベルで、描かず、重なりでは幅 0 とする。`Func<double, string>` の形は持たない（`design-decisions.md`）
- **ラベルの文字（行 I1c、Issue #266）**: ラベルの文字は、計画が持つ文字の置き場（軸ごとの `char` の配列。足りなければ 2 倍にして、縮めない）に書き、ラベルは置き場の中の始まりと長さで持つ。文字列（`string`）は作らない。記録は span を受ける `DrawText`（§5.1）で、測るのは文字で引く整形のキャッシュ（§5.6）である。既定の書式（数と日時、上の「書式」）も利用者の書式（行 G3 の `TickFormatter`・`TimeTickFormatter`。もとから span に書くデリゲート）も、今は span に書いた文字を表で文字列にしている。行 I1c からは、今と同じ 64 文字の作業領域（`TickFormat.BufferLength`）に書かせ、書けた文字を置き場へ写す。偽を返すか `charsWritten` が範囲の外なら、今までどおり `InvalidOperationException` である（上の「利用者の書式」の契約は変えない。PR #267 のレビュー）。行 G3 からの文字列の表（`LabelTable`、4,096 項目の LRU）は要らなくなるので消す（`.cursor/rules/no-dead-code.mdc`）

#### 確保

- 同じ仕様の描き直しは、配置も記録もやり直さず、確保しない（§4.8 の差分）。domain が変わった描き直しも、目盛りの値がすでに表と整形のキャッシュにあれば（前に描いた domain に戻るときなど）確保しない。y のラベルの幅がパネルの幅 W を決めるので、y の domain が変わると W が変わりうる。W + 1 個の境界の配列（主と副の x の境界と、横の規則線が使う y の境界）は、これまでで最も広い幅以上の長さで持ち（足りなくなったら 2 倍に広げる。PR #480 のレビュー）、狭い幅ではその先頭を使う。幅が変わっても作り直さない。最近の 4 つの幅の分を持ち回す作りでは、中心を保って 3 桁拡大する台本が 5 つ以上の幅を巡り、温まった後も幅が戻るフレームで 1 回 9 KB ほど確保した（Issue #474）。行 R3b1 の Issue #711 から、これらの配列と、目盛りの候補の配列・ラベルの文字の置き場の大きさも、§8.5 の 3 つの決まりに従う（目盛りの候補の配列と文字の置き場は §8.5 の決まり 3 に入る。Issue #711 の PR #717 の問いへの決定、2026-12-05。境界の配列は、実装の PR が §8.5 の表に足す）
- 新しい目盛りの値が出るとき、行 G3 から行 I1c の前までは、ラベルの `string` と整形の結果（`ShapedText`、§5.6）を確保した。測った値（Issue #266、Windows の WARP、1,280 × 720、x の domain を毎フレーム 1,370 ずらして x のラベルがすべて新しくなる場面、500 フレームの平均）: 1 フレーム 8.0 KB（DirectWrite）、11.2 KB（偽の文字のバックエンド）。目盛りの候補の組をいくつも測る（上の手順）ので、1 フレームに整形するラベルは見えている数より多い。DirectWrite の `Shape` だけで、7 文字の新しいラベル 1 つに 480 B（`ShapedText` の配列を含む）。行 I1c からは、既定の書式なら、ズームやパンで新しいラベルが出続けても確保しない（上の「ラベルの文字」と §5.1・§5.6）。行 I1c の実装は、最初に DirectWrite の整形の残りの確保（`ShapedText` を除いた分）を測り、あれば同じ行で使い回しの置き場にする

#### 計測

- NativeAOT の Release で、ガイド（目盛りの選び方・配置・ラベルの記録）の CPU 時間を、同じ仕様の描き直し（キャッシュに当たる）と、domain を毎回変える描き直し（新しいラベルの書式・計測・整形を含む）の 2 つで測り、`docs/benchmarks/` に記録する（`.cursor/rules/bench.mdc`）
- **行 G6a**（Issue #230）: NativeAOT の Release、1,920 × 1,080、ハードウェアの D3D11、3 回で、1e9 点の `float`（メモリマップ）の系列 2 本を左の y と右の y（`ScaleY2`）に載せ、主の x（`UniformColumn`）に上の変換の軸を付けた場面の 1 フレームの CPU と GPU の時間と確保を、同じ 2 本を左の y 1 本に載せた場面と比べる（y の domain を毎フレーム変える。要件 P-1）。記録は `docs/benchmarks/g6a-axes.md`
- **行 G6b**（Issue #238）: NativeAOT の Release、1,920 × 1,080、ハードウェアの D3D11、3 回で、1e9 点の `float`（メモリマップ）の系列を 8 カテゴリ（行の区間に並ぶ）で分けた wrap（3 列 3 行、`Fixed`）と、同じ系列の 1 パネルを比べ、作る時間と 1 フレームの CPU と GPU の時間と確保を測る（要件 P-1）。カテゴリが行に混ざる場合は、集める列が 1e9 行で約 12 GB になるので、1e8 点で同じものを測る。記録は `docs/benchmarks/g6b-facets.md`
- **行 G6c**（Issue #254）: NativeAOT の Release、1,920 × 1,080、ハードウェアの D3D11、3 回で、2 × 2 の grid の 4 つのプロットに同じ 1e9 点の `float`（メモリマップ）の系列を描いた図（ピラミッドは 1 つを共有）と、同じ系列の 1 枚の図を比べ、作る時間と 1 フレームの CPU と GPU の時間と確保を測る（要件 P-1）。記録は `docs/benchmarks/g6c-figures.md`

### 4.7 テーマ

色・フォント・線の幅・余白・目盛りの長さを 1 つの `Theme` にまとめる。ライトとダークの既定テーマを持ち、プロットごとに一部を上書きできる。

**行 G3 の形**（Issue #111）:

```csharp
namespace HyperPlot;

public sealed record Theme                    // コンストラクタは private。Light か Dark から with で作る
{
    public static Theme Light { get; }
    public static Theme Dark { get; }
    public Color Background { get; init; }       // 描画先の全体
    public Color PanelBackground { get; init; }  // パネル
    public Color Foreground { get; init; }       // タイトル・ラベル・凡例の文字
    public Color AxisColor { get; init; }        // 軸の線と目盛り
    public Color GridColor { get; init; }
    public string FontFamily { get; init; }
    public string Locale { get; init; }          // TextStyle.Locale（§5.6）
    public float TitleSize { get; init; }        // 文字の大きさ、DIP
    public float AxisTitleSize { get; init; }
    public float TickLabelSize { get; init; }
    public float LegendSize { get; init; }
    public float AxisWidth { get; init; }        // 線の太さ、DIP
    public float GridWidth { get; init; }
    public float TickWidth { get; init; }
    public float TickLength { get; init; }       // 長さ、DIP
    public float Padding { get; init; }          // 描画先の縁と図の間
    public float Spacing { get; init; }          // タイトル・凡例・軸・ラベルの間
    public float LegendSwatch { get; init; }     // 凡例の線の見本の長さ
    public float TickSpacingX { get; init; }     // 下の横の軸の目盛りの目標の間隔（§4.6 の ρt）。flip でも下の軸
    public float TickSpacingY { get; init; }     // 左の縦の軸の目盛りの目標の間隔
    public bool ShowAxes { get; init; }          // 軸の線・目盛り・ラベル・軸のタイトル
    public bool ShowGrid { get; init; }
    public Palette Palette { get; init; }        // 行 G7a。系列の既定の色（§4.1）
    public float ColorBarThickness { get; init; }// 行 G7c。カラーバーの太さ、DIP（§4.6）
    public float ColorBarLength { get; init; }   // 行 G7c。カラーバーの長さの上限、DIP。下限はその半分
    public float SubtitleSize { get; init; }     // 行 I4a。副題の文字の大きさ、DIP（§4.6）
    public float CaptionSize { get; init; }      // 行 I4a。注記の文字の大きさ、DIP（§4.6）
}
```

| メンバー | `Light` | `Dark` |
| --- | --- | --- |
| `Background`・`PanelBackground` | (255, 255, 255, 255) | (24, 24, 27, 255) |
| `Foreground` | (34, 34, 34, 255) | (230, 230, 230, 255) |
| `AxisColor` | (34, 34, 34, 255) | (200, 200, 200, 255) |
| `GridColor` | (229, 229, 229, 255) | (60, 60, 64, 255) |
| `FontFamily`・`Locale` | "Segoe UI"・"en-us"（`TextStyle` の既定と同じ） | 同じ |
| `TitleSize`・`AxisTitleSize`・`TickLabelSize`・`LegendSize` | 16・13・12・12 | 同じ |
| `AxisWidth`・`GridWidth`・`TickWidth`・`TickLength` | 1・1・1・5 | 同じ |
| `Padding`・`Spacing`・`LegendSwatch` | 10・4・24 | 同じ |
| `TickSpacingX`・`TickSpacingY` | 100・60 | 同じ |
| `ShowAxes`・`ShowGrid` | 真・真 | 同じ |
| `Palette`（行 G7a） | `Palettes.Tab10` | 同じ |
| `ColorBarThickness`・`ColorBarLength`（行 G7c） | 16・200 | 同じ |
| `SubtitleSize`・`CaptionSize`（行 I4a） | 13・11 | 同じ |

- コンストラクタを private にするのは、すべてのメンバーに値のあるテーマから `with` で作らせ、値の欠けたテーマを作らせないためである。`Theme` は record の等しさ（中身）で比べ、§4.8 の差分は等しさで「見た目」を判断する
- **検査**（コンパイル、§4.8）: `PlotSpec.Theme` が null なら `ArgumentNullException`（行 G10 から `PlotSpec.Coord` も。`with { Coord = null! }` で作った仕様の経路）。次のときはメンバーの名前と値を書いた `ArgumentException`: `PolarCoordSpec` の `Start` が有限でない、`InnerRadius` が 0 以上 1 未満でない、`Theta` が名前のある値でない（行 G11。`with` で作った仕様の経路。`Coord.Polar` は同じ条件で `ArgumentOutOfRangeException`）。文字の大きさが有限で 0 より大きく、s を掛けて 512 以下（`TextStyle` の範囲、§5.1）でない。線の太さ・長さ・`Padding`・`Spacing`・`LegendSwatch` が有限で 0 以上でない。`TickSpacingX`・`TickSpacingY` が有限で 0 より大きくない。`FontFamily` か `Locale` が null か空。色はどの値でもよい
- **系列の既定の色**（行 G7a、Issue #153）: `Palette` が層の系列の色を決める（§4.1 の当て方）。ライトとダークで同じ tab10 にする（Grill の決定）。`Palette` は中身で比べるので、`Theme` の record の等しさは中身の等しさのままである。パレットだけが変わったら、§4.8 の「見た目」の段（配置と記録だけをやり直す）
- **検査**（行 G7a）: `Palette` が null なら、コンパイルが `ArgumentNullException`（`with` で作ったテーマの経路。`Coord` と同じ形）。0 色のパレットは作れない（`Palette` のコンストラクタが `ArgumentException`）
- **検査**（行 G7c）: `ColorBarThickness` と `ColorBarLength` が有限で 0 より大きくなければ、メンバーの名前と値を書いた `ArgumentException`（ほかの寸法と同じ形）。色の項がないプロットでも検査する

### 4.8 コンパイル

`PlotSpec` を `PlotPlan` にする段である。

1. 列の参照を解決し、型とレイヤーのエンコーディングの整合を確かめる（誤りは例外で返す）
2. スケールを学習する（§4.2）
3. Stat・変換の仕事をワーカーに出す（§4.3）
4. 必要な索引（LOD、タイル）がなければワーカーに作らせる
5. ガイドとパネルを配置する（§4.6）

ワーカーの仕事が終わるまでの間は、終わったものから描く。索引ができるまで時系列は「チャンクの統計だけの粗い表示」で描き、それと分かる印をホストへ通知する（要件 P-2）。これを行うのは `PlotEngine` で（行 W1b1・W1b2、下の「`PlotEngine` の待たない描き方」）、`HeadlessRenderer` は待つ（下の「ヘッドレスの待ち方」）。

**範囲の幅**（Issue #403 の決定、2026-12-19）: domain とビュー範囲の `ScaleRange` は、両端が有限であることに加えて、幅（上端の差 − 下端の差）が `double` で有限である（不変条件、§11 の 6）。両端が有限でも、−`double.MaxValue` から `double.MaxValue` の幅は ∞ で、写像 (d − 下端の差) / 幅 は有限な d をすべて 0（パネルの片方の端）に、∞ / ∞ になる点を NaN に写し、目盛りも選べない（Issue #403 の再現）。幅を確かめるのは `ScaleRange` の 1 つの関数で、次の入口がそれを使う。端が ∞ の範囲を断る今の契約を、幅に広げる形である。MaxValue を超える広がりを描く要件はない。幅が ∞ になりうるのは、`double` の列の linear と、変換が大きな値を返す pow と利用者の変換である。time のスケールと整数の列は差を `Int128` で引くので幅が 2^64 以下、log と symlog は写した値が小さい（log は約 −324 から 308、symlog は C がどれほど小さくても約 ±632）ので、どれもいつも有限で、検査は当たらない。band の軸の範囲はカテゴリの番号である

- 与えた domain: `WithDomain` と、`with` で入れた `Domain` のコンパイルの検査（下の「検査」）。変換のあるスケールは、変換した両端の幅を見る。`ArgumentException`
- 学んだ domain: 位置（主と二次）・色・大きさのスケール。§4.2 の無限大の端と同じく、列の名前と両端の値を書いた `InvalidOperationException` で、データで決まる誤りなので `RenderFrame` は投げない（下の「失敗」）。層の範囲を足した後で、その層の基線（§4.2）と、変換で写した両端までを含めて確かめるので、基線や写した幅で `double` を超えるときも、それを持ち込んだ層が失敗し、ほかの層の範囲で学ぶ。失敗するのは、仕様の順に足していって幅を有限でなくした層なので、どの層かは層の順で決まり、層を並べ替えると `WorkFailed` が名指す層も変わる
- ビュー: `SetView` と、制約の `ViewProposal.Set2D`（§6.2）。`ArgumentException`
- 選択: `Select` の範囲（§6.4）。`ArgumentException`
- 計測: `Measure` と `Statistics` の範囲と、`Measure` の 2 点の軸ごとの差（§6.5）。`ArgumentException`
- 画像の `Extent`: `Right − Left` か `Top − Bottom` が有限でなければ、`Extent` の値が有限でないときと同じ `ArgumentOutOfRangeException`（`ArgumentException` の派生。§4.1 の「行 G9 の image」）
- 操作が作る範囲: パン・ズーム・矩形ズーム・アニメーションの補間・二次のスケールの追従の範囲は、§6.2 のズームの限界が幅を確かめ、有限でなければその変化を拒む（ビューは変わらず、知らせない）。nice の拡張（§4.6）は、広げた範囲の端か幅が有限でなければ広げず、学んだ domain のまま描く（[−1e308, 1e308] に広げると、幅 2e308 は `double` の最大の約 1.8e308 を超える）。Y の自動範囲（§6.2）は、見つけた Y の幅が有限でなければ前の Y を残す
- 1 を超える割合を幅に掛ける式: 積があふれても和が `double` に収まるときだけ、半分ずつ計算する（2 で割る・掛けるのは丸めを変えないので、あふれないときと同じ値になる）。値が `double` に収まれば有限になる。値も `double` を超えるときの扱いは、入口ごとに次のとおり
  - パネルの外の画素の値（`PixelToView`、ヒットテストのカーソルの値）: `double` を超える値は ∞ になり、それを使う入口が断る
  - ビューより大きいパンと、二次のスケールの追従: ズームの限界がその変化を拒む
  - 計測のツール: 前の計測を残す
  - 注釈のドラッグ: 注釈を動かさない。動かした量が `double` を超えるときも同じ
  - アニメーションの補間: ズームの限界を通らないので、ここで有限にする。両端の差があふれるときは重みつきの和にするので、`double.MaxValue` より離れた 2 つの範囲の間も有限である
- 幅に掛けるのは 1 以下の割合か、幅を割った後の値に限る（下の「描く」の境界の式）。そうすれば、幅を使う式（写像・境界・ヒットテスト・目盛り・ズーム）の途中の値も有限である。これは丸めを入れても成り立つ。丸めは単調なので、1 以下の割合 f と有限な幅 w の積は fl(f · w) ≤ w で有限である。幅を割った値の k 倍は、k < W なら真の値が w (1 − 1/W) (1 + 2^−53) 以下で、W < 2^53 では w より小さいので、丸めた後も w 以下で有限である。k = W だけは (w / W) · W が w を 1 ulp 超えうるので、計算せず上端の差を置く。下端の差にこの積を足した値は、真の値が下端の差以上で上端の差より小さいので、丸めた後も有限である
- domain の外へ `double.MaxValue` より離れた点は、d − 下端の差 があふれる（Issue #403 の決定、2026-12-19）。そのときだけ、d と下端の差をそれぞれ 2 で割って差を引き、幅で割ってから割合を 2 倍する（差を割る前に 2 倍すると、またあふれる）。あふれないときは元の式とビットまで同じである。画素はパネルの外の有限な値になり、ほかの domain の外の点と同じく、線はパネルで切られて描かれ、ヒットテストもほかの見えない点と同じに扱う（§6.3 の `HitMode`）。写像・ヒットテスト・選択・注釈・目盛り・ビューの割合が、`ScaleRange` の同じ 1 つの関数を使う
- 空間タイル索引の範囲（§3.4）は、domain でもビューでもないので、この不変条件の外である（§3.4 の「量子化」）

**行 G1 のコンパイル**: G1 は 1〜2 と 4 を行う（Stat は G5b と G5c、配置は G3）。結果の `PlotPlan`（internal）は、レイヤーごとの X の列・Y のピラミッド・M4 の出力の場所・線の見た目と、x と y の domain（§4.2 の原点と差の組、行 D2）を持つ。domain は internal の値の型 `ScaleRange`（§3.6）で持ち、原点の選び方と付け直しはその 1 つの関数で行う。行 I1 のビューも同じ関数を使う。

- **検査**: 次のときは `ArgumentException`（null は `ArgumentNullException`）。`Data`・`Layers`・`ScaleX`・`ScaleY` が null、レイヤーが null。列の参照が `default` か `Data` 以外の表を指す。Y の列が `Column<T>` でない（ピラミッドは `Column<T>` に作る）。レイヤーが `LineLayerSpec` でない、スケールが行 G2 の 6 種（`LinearScaleSpec`・`LogScaleSpec`・`SymlogScaleSpec`・`PowScaleSpec`・`TimeScaleSpec`・`TransformScaleSpec`）でない（行 G7b から、x の `BandScaleSpec` も取る。§4.2。写しのコンストラクタを通した利用者の派生を含む。メッセージに型の名前を書く。Geom を足す口は G4。利用者の変換は派生でなく `IScale` で足す、§4.2）。`with` で入れた `Domain` が、その種類の `WithDomain` の条件（linear・symlog・pow は有限で min < max、log はそれに加えて 0 < min、time は min < max、transform は両端の `Forward` が有限。どの種類も、スケールの空間の幅が有限、上の「範囲の幅」）を外れる。time のスケールの列が `long` の日時（`Column<long>` か整数の `UniformColumn`）でない。symlog の C・pow の k・time の単位と起点・transform の `IScale` は init を持たず、`Scale` の作り方の口だけが検査して入れるので、コンパイルは検査しない（落ちようがない）。`Style` が §5.1 の `LineStyle` の検査を外れるときは、記録の `RenderList.DrawPolyline` が `ArgumentOutOfRangeException`（`ArgumentException` の派生）を投げる。コンパイルが同じ検査を重ねても結果は変わらないので、重ねない（Issue #81）。X の単調性は M4 が確かめ（§5.5.1）、`InvalidOperationException` がそのまま出る。X の列の種類と step は検査しない。`Column` のコンストラクタは `private protected` なので列は `UniformColumn` か `Column<T>` だけで、`UniformColumn` の step は作るときに正と決まっている（§3.1）。落ちようのない検査は書かない（Issue #81）
- **索引**: Y の列ごとに `MinMaxPyramid` をプールで作る。同じ Y の列を指すレイヤーは、ピラミッドを 1 つ共有する。X が `Column<T>` なら `PlotWorkerPool.PrecomputeStats` で X の統計を先に計算させる（§5.5.1）。学習も、作られた統計を読む
- **差分（要件 G-13）**: 前のコンパイルの結果があれば、新しい仕様とノードの `Id` で比べ、変わった段だけをやり直す。`Id` が同じノードは変わっていない。違うノードは中身で分ける。表かレイヤーの列の参照が変わったら「データ」で、新しく要る Y の列のピラミッドを作り、要らなくなったものを解放し、domain を学び直す。スケールの種類か中身（`Domain`・`Zero`・symlog の C・pow の k・time の単位と起点・transform の `IScale` の参照）が変わったら「スケール」で、domain を決め直して M4 を引き直す。線の見た目（`Style`）か、スケールの `Reverse`・`Clamp` だけが変わったら「見た目」で、M4 の出力をそのまま使って記録し直す（reverse と clamp は画素への写像だけを変え、境界を変えない、§4.2）。レイヤーの数か並びが変わったら、残ったレイヤーの索引を使い回して、ほかの段をやり直す。差分は、作ったピラミッドの数・M4 を引いた数・記録した数を internal の数え口で数え、テストがそれを見る
- **ヘッドレスの待ち方**: `HeadlessRenderer.Render(PlotSpec)`（§7.5）は、描くたびに、使うピラミッドと X の統計が列の今の世代でそろうのを待ってから描く。ヘッドレスの出力は、いつ描いても同じでなければならないからである。ヘッドレスは UI のスレッドではないので、不変条件 7 に触れない。上の段落の暫定の表示とホストへの通知は、`PlotEngine` の行 W1b1・W1b2 で作る（下の「`PlotEngine` の待たない描き方」）
  - ピラミッドは internal の `MinMaxPyramid<T>.WhenComplete()`（§3.3）で待つ。`Completion` は最初の構築だけを表し、`Invalidate` の後の作り直しを知らせないからである。`WhenComplete` は、`IsComplete` が真ならすでに終わった `Task` を返し、偽なら世代の古いチャンクをすべて要求して、それらができて `IsComplete` が真になったときに終わる `Task` を返す
  - 散布の空間タイル索引は internal の `SpatialIndex.WhenComplete()`（§3.4）で待つ。配線は行 R3a で作る（§5.5.2 の「索引ができるまで」）
  - X が `Column<T>` なら、統計のないチャンク（`Invalidate` で捨てられたものを含む）があるときだけ `PlotWorkerPool.PrecomputeStats` を出して待つ
  - 版: 待つ前に、各レイヤーの X と Y の列の `Version` を読み、M4 を引いた後にその値を「引いたときの版」として持つ。次の `Render` は、読んだ版が引いたときの版と違えば引き直す。`Invalidate` は読み出しと並行してよい（`Column<T>` の XML ドキュメントの契約）ので、待ちや抽出の途中に来ることがある。そのとき持つ版は列の版より古いままなので、次の `Render` が引き直す。抽出の後に版を読むと、古い値で引いた結果に新しい版が付き、次の `Render` が引き直さない（PR #82 のレビュー）
  - 失敗: ピラミッドが `Fault` を持つか、`WhenComplete` か `PrecomputeStats` の `Task` が例外で終わったら、`Render` はその例外を包まずに投げ直す（`ExceptionDispatchInfo`）。失敗したチャンクは列の世代が進むまで作り直されない（§3.3 の規則 3）ので、`Render` は暫定の画像を描かない。`Fault` はピラミッドに残り、`WhenComplete` は呼ぶ前の `Fault` で終わる（§3.3）。そのため列を `Invalidate` しても、`HeadlessRenderer` がその列のピラミッドを持つ間（その列を描く仕様が続く間）は、その列を描けない。ホストで同じことが困るので、`PlotEngine` は行 W1b1 から、失敗を投げずに通知し、列の版が変わったら作り直す（下の「`PlotEngine` の待たない描き方」、Issue #282 の決定 15。`HeadlessRenderer` はこのまま。PR #82 のレビュー）
- **伸びる表（行 C4a、Issue #836）**: `AppendableTable` の表を描く計画は、フレームの始まりに公開された行数を 1 度だけ読み、その行数までを描く。図（§4.5）では、同じ表を描くプロットも同じ行数を使う。仕様は渡し直さなくてよく、行が増えただけのフレームは仕様のどの段もやり直さない
  - 計画は、利用者の仕様の表をピン（§3.5）に置き換えた仕様をコンパイルする。検査の例外、層の番号、ヒットテストの行の番号は、利用者の仕様のものと同じである
  - 追従する層: 下の 2 つに当たらない層は、1 つのピンを共有し、フレームごとに行数を進める。domain を学び直し、M4 を引き直す。LOD は追記したスレッドが作り終えているので、暫定にならない
  - 索引を取る層（point の層と、要素の層。要素の層は直交座標の rect・segment と、数の色の bar・rule・errorbar、§5.5.3 の行 R3e3）: 層ごとに自分のピンを持つ。131,072 行までは CPU の道で、フレームごとに進める。超えたら、増えた行数の新しいピンで、裏で索引を作る（上の W1b2 の「層だけの仕事」と同じ道）。新しい層に描くものができるまでは前のピンの絵を描き、フレームは暫定である。131,072 行をまたぐ層も同じに、またぐ前の行数の絵を描いて待つ
  - 索引を取る層の差し替え: 索引ができただけでは差し替えない。索引ができた直後の層には、要素も、密度の絵も、GPU のページやタイルもまだないからである
    - 計画は、フレームの記録の後に、控えている層を同じ画面で走査し、描かない別のリストに記録する。これで要素の読み取り、絵、転送が進む
    - 全パネルで、要素か、タイルのそろった絵（point の層はページかタイル。数の色か大きさがあれば、エンコードと、番号のページか平均の色の面も）が描けたら、次のフレームで差し替える。画面が動いている間は、動かした絵でもよい
    - point の層は、描き方（生の点か密度）と間引きの段を、描いている層から引き継ぐ。控えている層は予算の選択に数えない
    - キャッシュが描いている層のもので埋まって新しい層の分が入らないときと、索引ができてから 5 秒を過ぎたとき（Issue #504 の決定 33）は、そろわなくても差し替える。古い行数の絵がいつまでも残らないようにするためである。この 2 つの場合は、新しい層の分が送られるまでの間、層が欠けることがある
    - 新しい層の仕事（索引、エンコード、ページの読み）が失敗したときは、描くものを待たずに差し替え、そのフレームで失敗を知らせる（`WorkFailed`）。次の行が来たら作り直す
  - 全行を計算し直す層（Stat の層と、数の x の積み上げ）: 131,072 行を超えた point の層と同じに、裏で作ってから差し替える（Issue #835 の決定 5）。差分だけの計算はしない
  - 作る仕事は、層ごとに同時に 1 つだけである。走っている間に来た行は、次の仕事が引き受ける。行が来るたびに仕事を捨てると、伸び続ける表では絵が一度も替わらない
  - 行の数の上限（polar の rect・segment の 131,072 行、polar の point の 1e7 行など）は、フレームごとに確かめる。`PlotEngine` では、超えた層だけを描かず `WorkFailed` で 1 回知らせ、ほかの層は描き続ける。`HeadlessRenderer` は例外を投げる
  - ヘッドレスは、呼んだときの行数を全部の層で描く。待って描くので、暫定はない
- **`PlotEngine` の待たない描き方（行 W1b1・W1b2、Issue #282・#291）**: `PlotEngine.RenderFrame` は、索引とワーカーの仕事を待たずに、そのときあるもので描く（不変条件 7）。行 W1b1 はフレームの中の待ちをなくし、行 W1b2 は層を作る段の待ちをなくす（Issue #291 の決定 1）。
  - 待つかどうかは計画が持つ。`HeadlessRenderer` は待ち、`PlotEngine` は待たない形で作る。層ごとの口 `Poll` は、待つときは待ってから「できた」を返し、待たないときは「できた」「前の版を描く」「まだ描かない」のどれかを返す（行 W1b1 の実装）
  - ピラミッドの層: M4 の暫定の結果（統計のあるチャンクで代える、§3.3・§5.5.1 の `IsProvisional`）で描く。各フレームで、計画が持つピラミッドの古い世代のチャンクを、待たずに要求し直す（`WhenComplete` の要求と同じ。見えない範囲のチャンクも作られる）
  - 学習: 統計ができているチャンクから学ぶ。統計のまだないチャンクがあれば、その domain は暫定で、暫定の間はフレームごとに学び直す。全体表示（§6.2 の「ビューと domain」）はそれに付いていき、利用者がズームやパンで動かしたビューは動かさない
    - ピラミッドのない列（色の列、rect・segment・text の列、ラスタの値、Stat の元の列、層を待つ間の X）は、統計がなければワーカーに計算させる（列の版ごとに 1 回）。呼んだスレッドで列を全部走査しない（Issue #291 の決定 3）
    - `Invalidate` の後で統計を計算し直すチャンクは、前の値の統計で代える（暫定）。ピラミッドの古い世代のチャンクと同じ扱いで、データを流し込むたびに domain が空に戻らない（行 W1b1 の実装。テストで domain が [0, 1] に落ちることが分かった）
    - 統計のないチャンクは学習から外す。区間の両端のチャンクの一部は、今と同じく呼んだスレッドで計算する（チャンク 1 つ分まで）
  - ワーカーの結果の層（積み上げのセルの和と累積、カテゴリごとの最小と最大、縦の rule のカテゴリの数、統計のまだない `Column<T>` の X、rule の単調性の確認に要る統計）: 最初の構築の間は、その層を描かない。`Invalidate` の後に作り直す間は、前の版の結果を描き続け、フレームを暫定にする。前の版は、新しい版ができたら差し替えて捨てる（Issue #291 の決定 4。ちらつかないため）。描かない層の M4 の系列は、そのフレームの抽出から外す（データを読まない）
  - 行 W1b2 の前まで待ったもの: Stat の派生の表、数の x の積み上げ、`ColorBy`・`FillBy` で分けた系列の集め、ファセットのパネルと集め。これらは層を作る段でワーカーを待った。行 W1b2 からは下の「層を作る段」で、フレームの外で作る。ラスタのミップマップの更新も行 W1b3 の前まで待った。行 W1b3 からは下の「ラスタ」の項のとおり待たない（Issue #297 の決定 1、Issue #314）
  - **層を作る段（行 W1b2、Issue #297）**: 上の 4 つの層を、フレームの外で作る
    - 計算: 層を作る計算（Stat の派生の表、積み上げの和集合と積み上げの列、分けた系列とファセットの集め、そのための範囲と統計）は、今の同期の形のまま、ピラミッドの保管庫ごと（1 つのプロットなら計画ごと、図なら図ごと）に 1 つの .NET のスレッドプールのタスクで、作る層を順に作る。タスクはワーカーの仕事を待ってよい（UI のスレッドではない）。呼んだスレッドで列を全部走査していた所（統計のない列の範囲、210 万行未満の積み上げ）も、このタスクに移る（決定 2・10。決定 3 の違反をなくす）
    - フレームは、タスクが作り終えたかを待たずに見る。作り終えた層は、計画のスレッドで系列を登録し、ピラミッドを取りに行かせる。M4 の一括抽出（`M4Batch`）とピラミッドの保管庫は、計画のスレッドだけが触る（§8.1 のスレッドの約束のまま）
    - 一括抽出は層ごとに持つ（今はパネルごと）。抽出は今と同じく、全部の層の一括をまとめて 1 回で行い、記録はその層の一括を読む。層を差し替えるときは、その層の一括を取り替えるだけで、ほかの層は作り直さない（決定 6）
    - 列の版が変わったら、その層だけを裏で作り直す。ほかの層の結果（カテゴリの最小と最大など）は捨てない（決定 3）。新しい層はピラミッドを取りに行くが、描かずに古い層と並べて置き、新しい層の `Poll` が「できた」になってから差し替えて、古い層を放す。それまでは古い層を描き、フレームは暫定（決定 7。決定 4 をピラミッドが粗い間も守る）
    - データの段の変更（仕様が新しい列を指す）で作る層は最初の構築で、できるまで描かない。前の仕様の層は描かない（決定 9）
    - 分けた系列とファセットの集め直しは、今と同じく同じ列に上書きする（メモリを増やさない）。集め直しの間は、その途中の値を暫定として描き、終わったら列を `Invalidate` する（決定 4）
    - ファセットのパネルが分からない間（最初の構築）は、背景とプロットのタイトルだけを描いてフレームを暫定にし、パネルが分かった次のフレームで配置する（Issue #291 の決定 5）
    - 作る段の失敗（ワーカーの例外、ビンやセルの数の上限、単調でない積み上げの x、ファセットのパネルの数の上限）は `WorkFailed` で知らせ、その層を描かず、列の版が変わったらもう一度試す。ファセットのパネルの数の上限は、パネルがなければどの層も描けないので、プロットの全部の層の失敗にする（決定 5・11）
    - 作っている途中で計画を捨てるとき（仕様の変更、エンジンの `Dispose`）は、タスクを待たない。タスクは自分の結果を自分で捨てる（作った列を放す）。プールを捨てた後なら、残りの仕事は `ObjectDisposedException` で終わる（決定 8）
    - ヘッドレス（`HeadlessRenderer`）は今のとおり、層を作り終えるまで待つ（同じ計算を呼んだスレッドで回してよい）
    - 行 W1b2 の実装:
      - タスクの列は、ピラミッドの保管庫ごとに 1 つ持つ（1 つのプロットなら計画ごと、図ならプロットで共有する 1 つ）。列は 1 つの .NET のスレッドプールのタスクで、積まれた仕事を順に回す。図のプロットが同じ列のピラミッドを 2 度作らないためである。仕事は作ったときの仕様、ファセット、パネルの行を持ち、計画のほかの状態には触らない
      - 全部の層を作る仕事（最初の構築、データの段の変更、失敗のもう一度、描画先の成長、スケールの空間の変化、ファセットを探し直すとき）の間は、背景とタイトルだけを描く。列の版が変わった層は、その層だけの仕事で、全パネルの新しい層を作る
      - 仕事はピラミッドを保管庫に「予約」し（使う計画がなくても捨てない）、計画が層を受け取るときに計画の持ち分に変える。捨てた仕事は予約を戻す。保管庫は変えるたびに項目の新しい写しを出すので、フレームの読みはロックを取らない（ロックの初めての待ちは確保する。Issue #304）
      - 作るときに失敗した層は、何も描かない層で、層の列（ファセットの失敗ではファセットの列も）の版を持つ。その版が動いたらもう一度作る。もう一度作る仕事が走っている間は、失敗はその版を持ち、次のフレームが仕事をやり直さない
      - ファセットの失敗では、パネルを何も描かない層の 1 枚にし、ファセットを捨てる。次に全部の層を作る仕事が、ファセットを探し直す
      - ファセットの集め直しは、ファセットの行を持つ数を持ち、それが 0 になるまで `Dispose` を延ばす。全部の層を作る仕事は、ファセットを探し直すときだけ、走っている集め直しを捨てる
      - 並べて置いた層は、`Poll` が「できた」で、かつ読むピラミッドができたとき（`RequestStale` が真）に差し替える。ピラミッドが粗いまま差し替えると、前の層より粗い絵に戻る（決定 7。PR #311 のレビュー）。差し替えまで描いている層は `Stale` のままなので、同じ版で作った層が並んでいる間は、作り直しを始めない
      - 古い層を放すときは、先に、どの層も読まなくなったピラミッドを放し（処理中のチャンクを待つ）、その後に層とファセットを放す。層とファセットは、集めた列（ネイティブメモリ）を解放するので、逆の順では、ワーカーが解放済みの列を読みうる（PR #311 のレビュー）。仕事が自分の結果を捨てるときも、予約を戻してから層を放す
  - **ラスタ（行 W1b3、Issue #297 の決定 1、Issue #314）**: ミップマップの更新をフレームの外で行う（§3.7 の「更新の進め方」）。最初の更新が終わるまでは、その層を描かない（Pending）。`Invalidate` の後の更新の間は、GPU にもう置いてあるタイルだけを描き（Previous）、タイルを 1 枚も送らない。段 0（元の列）も送らない（Issue #291 の決定 6、Issue #314 の決定 2・3）。どちらの間もフレームは暫定。更新が失敗した行を二度と作り直さない不具合（`_seenGenerations` を平均の前に進める）もここで直す（Issue #314 の決定 4）
  - 上のどれかに当たったフレームは暫定である。`IsProvisional` は最後に描いたフレームが暫定かを返し、真と偽が入れ替わったフレームの終わりに `ProvisionalChanged` を 1 回出す（不変条件 4 の通知）。暫定の間は、`RenderFrame` の終わりに次のフレームを要求し、次のフレームは学び直して抽出し直す（アニメーションと同じ形、§6.2）。ワーカーから UI のスレッドへ知らせる仕組みは作らない（`design-decisions.md`）
  - 失敗: ワーカーの失敗（ピラミッドの `Fault`、X の統計・カテゴリの最小と最大・積み上げの仕事の例外）と、データで決まる誤り（単調でない X、学ぶ domain の無限の端と有限でない幅、行 W1b2 からは Stat のビンやセルの数の上限、ファセットのパネルの数の上限）で `RenderFrame` は投げない（Issue #291 の決定 2）。仕様の誤り（列の型、引数の値）は今どおり `SetPlot` と `RenderFrame` から投げる
    - 失敗した層は描かず、学習にも入れない。`WorkFailed` は失敗ごとに 1 回出す（§7.1）。計画は失敗を仕様の層の位置で持つので、ファセットの全パネルでその層を描かず、1 回だけ知らせる
    - その層の列のどれかの版が変わったら、層を作り直してもう一度試す。`Fault` を持つピラミッドに作り直しを頼むのでなく、新しいピラミッドを作るので、§3.3 の規則 3 は変えない（図の他のプロットと共有するピラミッドも作り直す。そのプロットは同じ列の版の変化で層を作り直す）。ほかの理由で層を作り直したとき（データの段、描画先の成長）も、もう一度試す
    - 抽出の中の系列の失敗（単調でない X など）は、系列に付けた層の位置で、その層の失敗にする。抽出は投げずに、系列ごとの失敗を残す
    - 失敗した層だけが残ったフレームは暫定ではない（待っても描けるものがない）
  - 暫定の間のフレームも、温まった後は確保しない（不変条件 3）
  - テスト: エンジンには、ヘッドレスと同じく待つ形にする internal の口（`WaitsForIndexes`、テストだけ）がある。対話のテストは、ワーカーの速さによらず、待ったフレームが描くものを見る。待たないフレームは、それを見るテストで確かめる（§10 の W1b1 の行。行 W1b1 の実装）
- **描く**: プロットの領域は描画先の全体である（行 G3 からは配置のパネル。下の「行 G3 のコンパイル」）。x の domain の差から画素列の境界（W + 1 個、x の原点からの差。k 番目は 下端の差 + (幅 / W) · k。幅 · k / W の順では、幅 1.6e308 で k = 2 から積が ∞ にあふれ、境界が増加しないとして `ArgumentException` になった。Issue #403。最後の k = W は計算せず、上端の差をそのまま置く。(幅 / W) · W は丸めで幅より 1 ulp 大きくなりえ、幅が `double.MaxValue` に近いと ∞ になる。横の規則線の y の境界（H + 1 個）も同じ式と同じ最後の境界で作る）を作り、x と y の domain の原点を `ScaleOrigin` にして `M4Batch` で全レイヤーを引き（domain の幅が狭く、倍精度の W + 1 個の境界の差が狭義に増加しないときは、`M4Batch` に渡す前に、x の domain と描画先の幅を書いた `ArgumentException` にする。差で計算し、下端の差は [0, 1) にあるので（原点を `long` に収めたときを除く。そのときは値の ulp に比べて狭い domain が当たる、§3.6）、値の大きさによらず、幅が約 W × 2^−53 より狭い domain だけが当たる。例は幅 1,000 の `[0.5, 0.5 + 1e-14]` で、0.5 の 1 ulp は 2^−53（約 1.1e-16）、境界の間隔は 1e-17 なので、隣り合う境界が同じ値になる）、y の domain の差で画素に写して（倍精度）、レイヤーの順に `RenderList` の折れ線として記録する。同じ仕様を描き直すとき、温まった後は確保しない（不変条件 3）

**行 G4 のコンパイル**（Issue #120）: レイヤーは行 G4 の 9 種（`LineLayerSpec` と §4.1 の 8 つと `CustomLayerSpec`）で、知らない派生は今と同じ `ArgumentException`。

- **検査**: チャネルの参照（`default`・別の表）、ピラミッドを作るチャネルが `Column<T>`、X（と横の Rule の Y）の単調性は、線と同じ（単調性は M4 か境界の探索が確かめ、`InvalidOperationException`）。`RuleLayerSpec` の X と Y のちょうど 1 つが `default` でない。`Baseline` が有限、`Width` が null か有限で正、`CapWidth` が有限で 0 以上、`Fill` はどの色でもよい。time のスケールは、そのスケールに乗るすべてのチャネルが `long` の日時の列。segment と rect の要素の上限（131,072、§5.5.3）は、コンパイルで確かめる
- **差分**: チャネルの参照が変わったら「データ」、`Baseline` と Bar の `Width` が変わったら学習の範囲が変わるので「スケール」と同じ段（domain を決め直して M4 を引き直す）、`Fill`・`Outline`・`Style`・`Mode`・`CapWidth`・`Label` だけなら「見た目」。`CustomLayerSpec` は `Geom` の参照が変わったら「データ」で、同じ参照の新しいノードは「スケール」と同じ段で、domain を学び直して記録し直す（`IGeom` の中身が変わったことを計画は知らないので、利用者は新しいノードを作って知らせる。Issue #124）
- **差分（行 G10）**: `PlotSpec.Coord` の flip が変わったら、配置と境界と M4 をやり直す（「スケール」と同じ段）。同じノード、または同じ種類で同じ flip なら何もしない
- **差分（行 G11）**: 座標系の種類（cartesian と polar）、`Theta`、`InnerRadius` が変わったら「スケール」の段（沿う向きの画素の数と M4 の境界が変わる）。`Start` と `Clockwise` だけが変わったら、配置と記録だけをやり直す（区切りの数は変わらない）。同じ値なら何もしない
- **差分（行 G7a）**: `Theme.Palette` だけが変わったら「見た目」の段（配置と記録だけ。`Theme` の等しさで判断する）。層の色を指定した・外した変化は、ほかの見た目と同じく層の新しいノードなので「見た目」
- **差分（行 G7b）**: カテゴリの列が変わったら「データ」の段。band の `PaddingInner`・`PaddingOuter`・`Align` が変わったら「スケール」の段（配置と境界をやり直す）。`Reverse` と `Title` は「見た目」の段（配置と記録）。連続のスケールと同じ分け方
- **検査（行 G7c）**: §4.1 の「行 G7c の色のチャネル」と §4.2 の「行 G7c の色のスケール」の `ArgumentException`（チャネルの参照、列の長さ、Geom と列の種類、定数の色との組、`FillBy` の線の Geom、独自 Geom、256 カテゴリ、カテゴリの x の bar を色で分けるときの nk × nx ≤ 2^24、スケールと列の種類、カテゴリの並び、diverging の中点）を、学習の前にコンパイルが確かめる（中点だけは学習の後）。`ScaleColor` を `with` で作った中のスケールは位置のスケールと同じ検査を通す。131,072 の上限の `InvalidOperationException` は、数の x の bar では見える棒を数える記録の段で、rect とカテゴリの x の bar では総数でコンパイルが投げる
- **差分（行 G7c）**: 色の列の参照（`ColorBy`・`FillBy`）が変わったら「データ」の段で、分けた系列（§5.5.3 の区間か集めた列）を作り直す。`ScaleColor` の中のスケールの domain・変換・`Mid`・`Nice`・`Zero` は「スケール」の段で、色の domain を学び直し、記録し直す（位置の M4 は引き直さない。色は位置の境界を変えない）。`Palette`・`Map`・中のスケールの `Reverse`・`Title` だけが変わったら「見た目」の段（配置と記録だけ）。スケールの種類（ordinal と連続）が変わったら、列の検査からやり直す（「データ」）
- **検査（行 R3f）**: 学習の前にコンパイルが確かめる。`SizeBy` がカテゴリの列、`ShapeBy` がカテゴリでない列、どちらかが `default` の参照か別の表の列か長さの違う列なら、層の番号と列の名前を書いた `ArgumentException`。`ShapeBy` のカテゴリの数が `Shapes` の数を超える、`ShapeBy` の列のカテゴリの並びが層の間で違う、も `ArgumentException`。`SizeBy` を持つ層の行の数が 131,072 を超えても例外にしない（行 R3d2 で外した。数の列の `ColorBy` も同じ）。`with` で入れたスケールは、`RangeMin`・`RangeMax` が 0 < min ≤ max ≤ 512 でない、`Shapes` が null・空・名前のない値・重なる値を持つ、中のスケールが null、で例外（null は `ArgumentNullException`、ほかは `ArgumentException`）。中のスケールは位置のスケールと同じ検査を通す。`SizeBy`・`ShapeBy` は point の層だけが持つので、ほかの Geom との組の検査はない
- **差分（行 R3f）**: §4.2 の「行 R3f の大きさと形のスケール」の「差分」のとおり
- **検査（行 R3b1）**: `Draw` と `DensityNorm` が名前のない値、`DensityThreshold` が 1 未満なら、層の番号を書いた `ArgumentOutOfRangeException`（`with` で入れた値も、コンパイルが確かめる）。`DensityMap` は null を許す。1e7 行を超える層の例外（行 R3a）は外す
- **差分（行 R3b1）**: `Draw`・`DensityThreshold`・`DensityNorm`・`DensityMap` だけが変わったら「見た目」（記録だけ。覚えた描き方は捨てて数え直す）
- **検査（行 R3d1）**: カテゴリの `ColorBy` で分けた point の層が `DensityMap` を持てば、層の番号を書いた `ArgumentException`（`with` で入れた値も、学習の前にコンパイルが確かめる。行の数によらない。§5.5.2 の「行 R3d1 のカテゴリの密度の合成」、Issue #499 の決定 4）
- **検査（行 R3d2）**: 足さない。数の列の `ColorBy` と `DensityMap` は一緒に持てて、密度は `DensityMap` が描いた点の数を写す（§5.5.2 の「行 R3d2 のエンコードの列」）
- **検査（行 G8）**: §4.1 の「行 G8 の text」の例外（列の参照・種類、`Format` とカテゴリのラベル、`Size`（倍率を掛けた 512 を含む）・`Offset`・揃え・回転の値、数の列の `ColorBy` と `FillBy`、`Color` と `ColorBy` の組）を、学習の前にコンパイルが確かめる。4,096 の上限（プロットの text の層の行の和）の `InvalidOperationException` も、列の長さだけで決まるので、学習の前に確かめる（データをなめない）
- **差分（行 G8）**: X・Y・`Text`・`ColorBy` の参照が変わったら「データ」の段。`Format` が変わったら、数のラベルの文字列を書き直し、配置と記録をやり直す（§5.5.3）。`Text` の列の版が変わったら、ほかの列の版と同じく学び直して M4 を引き直し、記録で文字列を書き直す（行 G8 の実装。版は層の列ごとに 1 つの道で見るので、ラベルの列だけを記録だけの道に分けない。位置の domain は変わらない）。`Color`・`Size`・揃え・ずらし・`Rotation`・`Label` だけなら「見た目」（配置と記録だけ。`Label` と `Size` は凡例の幅を変えうる）
- **検査（行 G9）**: §4.1 の「行 G9 の image」の例外（`Raster` の null、`Extent`・`Opacity`・`Origin`・`Interpolation` の値、polar、`ColorBy`・`FillBy`、ordinal のスケールと数のラスタ、`TransformScaleSpec` の色のスケールと数のラスタ）を、学習の前にコンパイルが確かめる
- **索引（行 G9）**: 計画はラスタ（参照の同一性）ごとにミップマップ（§3.7）を 1 つ持ち、同じラスタを使う層で共有する。ラスタの列の版が変わったら、変わったチャンクの行のタイルと上の段だけを作り直す（ピラミッドの `Invalidate` と同じ、§3.3）。ヘッドレス（§7.5）は、ピラミッドと同じく、描く前にミップマップが列の今の版でそろうのを待ち、見えるタイルがすべて GPU に届くまで、転送の予算によらず送ってから描く（§5.5.3。画像はいつ描いても同じ）
- **差分（行 G9）**: `Raster` の参照が変わったら「データ」の段（ミップマップを作り直す）。`Extent` が変わったら位置の domain が変わるので「スケール」の段。`Origin`・`Interpolation`・`Opacity`・`Label` だけなら「見た目」（配置と記録だけ）。ラスタの列の版が変わったら、ほかの列の版と同じく学び直し（色の domain）、記録し直す
- **検査（行 G5a）**: §4.1 の「行 G5a の Position」の例外（Geom が取らない種類の Position（area の `Dodge`、errorbar と縦の rule の `Stack`・`Fill`、Position を取らない Geom の `Identity` でない Position）、errorbar と縦の rule の数の x の `Dodge`、連続の色と `Stack`・`Fill`、0 でない `Baseline` と `Stack`・`Fill`、`Padding` の範囲、写しのコンストラクタで派生した知らない `PositionSpec`（型の名前））を、学習の前にコンパイルが確かめる。カテゴリの x の積み上げと、カテゴリの x の errorbar を色で分けるときのセルの上限（nk × nx ≤ 2^24、行 G7c と同じ数と文）も、学習の前に確かめる
- **索引（行 G5a）**: 積んだ層とカテゴリの x の errorbar・縦の rule は、ワーカーの仕事（§5.5.3 のセルの和・セルの最小と最大・累積の列と、そのピラミッド）を、行 G7b のカテゴリごとの最小・最大と同じく待ちの段で待ち、その後に学ぶ。作り直すのは、層の X・Y（YMin・YMax）・色のカテゴリの列のどれかの版が変わったときで、待ちの段で待つ（エンジンは行 W1b1 から待たずに、できるまで描かず、作り直しの間は前の版を描く。「`PlotEngine` の待たない描き方」）。数の x の積み上げは、累積の列の長さが版で変わりうるので、層の計画を作るときに作り、層の列の版が変わったら、描く前に層の計画を作り直す（行 G5a の実装）
- **差分（行 G5a）**: `Stack` か `Fill` が関わる `Position` の変化（`Identity` か `Dodge` と `Stack`・`Fill` の間、`Stack` と `Fill` の間）は「データ」の段（ワーカーの仕事か作る値が変わる）。`Identity` と `Dodge` の間の変化と、`Dodge` の `Padding` だけの変化は「見た目」の段（配置と記録だけ）。並べは置く場所を変えるだけで、ワーカーの仕事（カテゴリの x の errorbar・縦の rule の結果を含む）も domain も変わらない（§5.5.3）。同じ種類の新しいノード（`Stack` を新しく作り直した仕様）は何もしない
- **検査（行 G5b）**: §4.1 の「行 G5b の Stat」の例外（Geom と Stat の組、Stat の層の数の色の列、bin の bar の `Width` と、bin の bar と area の `Baseline`、bin と count の層の `Y`、summary の errorbar の `YMax`、Stat のない層の `default` の `Y`、`BinStatSpec` の値、`SummaryOp` の p、`IStat` の `StateLength`、写しのコンストラクタで派生した知らない `StatSpec`（型の名前））を、学習の前にコンパイルが確かめる。quantile のメモリの上限（セル × 順位 × 2 KB が 256 MB、§5.5.3）と、bin の区切りの数の上限（10,000）（`MaxBins` の値と、`Step` で割った区切りの数の両方）は、列のカテゴリの数と統計で決まるので、待ちの段の前に確かめる。time の x の bin は、そのスケールの列が `long` の日時であること（行 G2 の time の検査と同じ）
- **索引（行 G5b）**: Stat を持つ層は、層の計画を作るときにワーカーの Stat の仕事（§5.5.3）を待って派生の表を作り（ヘッドレス。エンジンは行 W1b2 から、フレームの外の層を作るタスクで作る。「`PlotEngine` の待たない描き方」の「層を作る段」）、その上で内側の層の計画を作る（行 G5a の数の x の積み上げと同じ）。学習は待ちの段の後で、派生の表から学ぶ。作り直すのは、層の列（X・Y・色のカテゴリ）のどれかの版が変わったとき（`Stale`）と、bin の層で x のスケールの空間（種類と変換の引数。domain は入らない）が変わったときで、層の計画ごと作り直す。x や y の domain だけの変化（ズーム）は作り直さない（行 G5b の実装。y の domain の変化で作り直すと、ヒストグラムの 1 フレームが 6〜9 ms になり確保もした）。`IStat` が投げた例外は、ワーカーの仕事の失敗として、包まずに `Render` から出る（ピラミッドの失敗と同じ）
- **差分（行 G5b）**: Stat の種類か引数（`BinStatSpec` の値、`SummaryOp`、`IStat` の参照）が変わったら「データ」の段（派生の表を作り直す）。Stat を持つ層の `Position` の変化も、`Identity` と `Dodge` の間や `Padding` だけの変化を含めて「データ」の段（bin の bar の場所は Stat の中で当てるので、行 G5a の「見た目」の段の例外）。同じ値の新しいノードは何もしない
- **検査（行 G5c）**: §4.1 の「行 G5c の Stat」の例外（Geom と Stat の組、density の層の `Y`、smooth の層の `default` の `Y`、Stat のない line と rect の `default` のチャネル、bin 2D の `XMin`・`YMin` の `default` と、それと違う `XMax`・`YMax`、bin 2D の層の `Fill`・`ColorBy`・`FillBy`・`Identity` でない `Position`、density の line と smooth の `Identity` でない `Position`、density の area の 0 でない `Baseline`、軸の `Output` が `Count` でない bin 2D、連続でない色のスケールの bin 2D、`with` で入れた範囲の外の `DensityStatSpec`・`SmoothStatSpec`・`Bin2DStatSpec`）を、学習の前にコンパイルが確かめる。bin 2D のセルの数の上限（131,072）と軸ごとの区切りの数の上限（10,000）は、列の統計で決まるので待ちの段の前に確かめる。time の x（bin 2D は time の y も）は、そのスケールの列が `long` の日時であること（行 G5b と同じ）
- **索引（行 G5c）**: 行 G5b と同じく、層の計画を作るときにワーカーの Stat の仕事を待って派生の表を作る（エンジンは行 W1b2 から、フレームの外で作る）。作り直すのは、層の列の版が変わったとき（`Stale`）と、x のスケールの空間（種類と変換の引数）が変わったとき（density・smooth・bin 2D。どれも x のスケールの空間で計算する）で、bin 2D は y のスケールの空間が変わったときも。domain だけの変化（ズーム）は作り直さない
- **差分（行 G5c）**: `DensityStatSpec`・`SmoothStatSpec`・`Bin2DStatSpec` の値（軸の `BinStatSpec` を含む）が変わったら「データ」の段。Stat を持つ層の `Position` の変化は行 G5b と同じく「データ」の段。同じ値の新しいノードは何もしない
- **検査（行 G6a）**: §4.1 の「行 G6a の軸」の例外（二次のスケールと層の組、同じ向きの 2 本の二次軸、`Side` の向きと側、二次のスケールの `SecondaryAxis`、色のスケールの中のスケールの `Side` と `SecondaryAxis`、polar の軸の指定、変換の軸の単調性）を、学習の前にコンパイルが確かめる。変換の軸の単調性は、学んだ domain の両端で確かめる（domain が決まった後、目盛りを選ぶ前）
- **差分（行 G6a）**: 層の `SecondaryX`・`SecondaryY` の変化は「データ」の段（層が写すスケールが変わり、M4 の画素列も変わる）。`ScaleX2`・`ScaleY2` の変化は、主のスケールの変化と同じ段（domain だけなら「スケール」、種類と変換なら「データ」。Stat を持つ層は、載るスケールの空間で作り直しを決める）。`Side` と `SecondaryAxis` の変化は「配置」の段（帯と目盛りが変わり、データの写しは変わらない。M4 は帯がパネルの幅を変えたときだけ）。`SecondaryAxis` は、行 G2 の `TransformScaleSpec` と同じく `Transform` を参照で、`Title` と `TickFormat` を値で比べ、同じ値の新しいノードは何もしない。毎フレーム仕様を作り直すホストは、`IScale` を 1 つ作って使い回す（XML に書く。新しい `IScale` を毎回作ると、毎フレーム配置の段になる）
- **検査（行 I4a、Issue #382 の決定 5・11・13）**: `Annotations` が null か null の要素を持てば `ArgumentNullException`（`with` の経路）、1,024 個を超えれば `ArgumentException`。各注釈について、値が有限でないもの、`Panel` が負、`Width`・`Size`・`Radius` が正で有限でないもの、`TextAnnotationSpec.Text` が null（`ArgumentNullException`）、名前のない `AnnotationCoord`・`MarkerShape`・揃え、二次のスケールのない軸の `Data2`、polar のプロットの `Data`・`Data2` の矩形と、polar のプロットで片方の軸がデータ、もう片方がパネルの割合の点（極の変換で写すか、パネルの矩形に置くかが決まらない。行 I4a の実装、Issue #386 の決定 2）は、注釈の番号を書いた `ArgumentException`（`ArgumentOutOfRangeException` は名前のない列挙の値）。`Subtitle`・`Caption` は `Title` と同じ文字の検査（§4.7）。注釈はスケールの domain の学習に加えない（データではない）
- **差分（行 I4a）**: `Subtitle`・`Caption` の変化は「配置」の段、`Annotations` の変化は「記録」の段（注釈はスケールも配置も変えない）
- **検査（行 G6b）**: §4.5 の「行 G6b のファセット」の例外を、学習の前にコンパイルが確かめる。パネルの数の上限は、パネルの鍵の区間の表（wrap は行 G7c の列の表、grid の組は計画の表、§4.5。待ちの段の前に作る）から行のある鍵を数えて確かめる
- **差分（行 G6b）**: `Facet` の種類か分ける列の変化は「データ」の段（パネルと分けた層を作り直す）。`Scales` の変化は「スケール」の段（学びと目盛りと M4）で、Stat の層があれば区切りの元が変わるので層を作り直す。`ColumnCount` の変化は「配置」の段（パネルの大きさが変わるので M4 も）。同じ値の新しいノードは何もしない
- **ビュー（行 I1a、Issue #266）**: `PlotEngine` は、パネルごとの軸のビュー範囲（§6.2）を計画に渡す。ビューのある軸は、学んで nice を当てた domain の代わりにビューの範囲で描く。ビューだけが変わったら「ビュー」の段で、目盛りを選び直し（配置。y のラベルの幅が変わればパネルの幅も）、M4 を引き直し、記録し直す。学習・データ・Stat の作り直しはしない（行 G5b の「domain だけの変化（ズーム）は作り直さない」と同じ）。ビューを持たない計画（`HeadlessRenderer`）は今と同じ
- **図の計画（行 G6c）**: `Render(FigureSpec)` は、プロットごとの計画（上の段のとおり）を持つ図の計画で描く。図の検査（§4.5 の「行 G6c の図」）は、プロットの計画の前に確かめる。ただしパネルの数の和は、各プロットのパネルの表（行 G6b）を作った後に数えるので、全プロットのコンパイル（検査とデータの段）の後、待ちの段の前に確かめる（PR #255 のレビュー）。セルが 1 画素未満の図（§4.6 の配置の 5）も全プロットをコンパイルして検査し、図のリストを空にして、待ち・取り出し・記録をしない。前のフレームの図のリストを残さず、小さすぎる図に置いた壊れた仕様も例外になる（PR #259 のレビュー）。図の計画は、セルの矩形を求め、各プロットの計画にその矩形で描かせ、全プロットの M4 の組を 1 回で取り出し、各プロットの計画は自分の描画のリストに、セルの左上のずれで直接記録し、変わっていないプロットは記録し直さない。図の計画は自分のリスト（セルの背景と図のタイトル）を持ち、描画先は図のリストとプロットのリストをセルの順（concat は並びの順、grid は `Cells` の順）に、1 つのフレームの中で続けて描く（`IGpuBackend.Draw` は開いたフレームの中で何度でも呼べる、§5.2）。どのリストも写さず、フレームの経路で写しも確保も増えない（実装で直した。1 つのリストにつなぐと、変わっていないプロットも毎フレーム記録し直すことになり、§10 の「ほかのプロットの記録の回数が変わらない」と両立しない。Issue #258）
- **差分（行 G6c）**: プロットは位置（concat は `Plots` の何番目か、grid は `Cells` の何番目か）で前の図と対応させる。対応するプロットの仕様の変化は、そのプロットの計画の中の差分（上の段）だけで、ほかのプロットは何もしない。プロットの数、並べ方（`Columns`・`Rows`・セルの位置とまたぎ）、`Spacing`、図の `Title` と `Theme` の余白とタイトルの大きさの変化は、セルの矩形を作り直し、矩形の変わったプロットを配置し直す（矩形の大きさが変われば M4 も）。増えたプロットは新しい計画で作り、減ったプロットの計画は捨てる。図の `Theme` の色だけの変化は記録し直すだけ。同じ値の新しいノード（図、セル、プロット）は何もしない
- **描く**: §5.5.3 の道で、レイヤーの順に、パネルで切り抜いて記録する。ピラミッドは、Y・YMin・YMax の列ごとに 1 つで、同じ列を指すチャネルは共有する（線と同じ）

**行 G3 のコンパイル**（Issue #111）: 5（配置、§4.6）を足す。順は、1 → 4（索引。ワーカーの仕事を待つ）→ 2（学習）→ 5（配置: y の目盛り、x の目盛り、nice）→ M4 → 記録で、nice が広げた domain で M4 を引く。

- **検査**: 上の検査に加えて、§4.7 のテーマの検査。`PlotSpec.Title`・`Label`・スケールの `Title` はどの文字列でも、null でもよい。time のスケールの domain が `DateTime` の範囲の外にかかるときの `InvalidOperationException`（§4.6）は、学習の後、配置で投げる
- **描く**: パネルは配置（§4.6）の整数の矩形で、境界の数 W はパネルの幅、画素への写し方はパネルの左上を原点にした §3.6 の写し方で、パネルで切り抜く。狭い domain の `ArgumentException` も、W をパネルの幅で数える。§4.6 の「描く順」のとおり、背景の `Clear`、パネル、グリッド、データ、軸、ラベル、タイトル、凡例の順に記録する。パネルの幅か高さが 1 未満なら、`Clear` だけを行う
- **差分**: 上の段に「配置」を足す。`PlotSpec.Title`・`Theme`、レイヤーの `Label`、スケールの `Title`・`TickFormat`（デリゲートの参照）だけが変わったら「見た目」で、配置と記録をやり直し、M4 は引き直さない。ただし、配置でパネルの幅 W が変わったら境界が変わるので M4 を引き直す（パネルの高さだけの変化は y の写像だけなので、記録だけ）。`Nice` が変わったら「スケール」。スケールの段（domain の変化）は目盛りを変えるので、配置もやり直す。同じ仕様の描き直しは、配置・M4・記録のどれもやり直さない。internal の数え口に「配置した数」を足す
- **ガイドのないテーマ**: `ShowAxes`・`ShowGrid` が偽、`Padding` が 0 で、タイトルとラベルがなければ、パネルは描画先の全体で、行 G2 までと同じ境界と写し方になる。パネルの矩形は `PanelBackground` で塗るので、`Background` と同じ色なら画素は行 G2 までの `Clear` の後と同じである。行 G1 と G2 のテスト（§10）は、このテーマで、手で組んだ記録との比較を続ける

### 4.9 C# API

```csharp
// 10 億点の等間隔の時系列（ファイルをメモリマップ）
var table = DataTable.Create()
    .Add("t", Column.Uniform(start: 0.0, step: 1e-6, length: 1_000_000_000))
    .Add("ch1", Column.MapFile<float>("ch1.f32"))
    .Build();
var t = table.Col<double>("t");
var ch1 = table.Col<float>("ch1");

var plot = Plot.Create(table)
    .Line(x: t, y: ch1, l => l.Color(Colors.Blue).Width(1))
    .ScaleX(Scale.Linear().WithTitle("Time [s]"))
    .Build();

view.Spec = plot; // HyperPlotView（WPF、行 W1a）

// ズーム・パンとホバーは、エンジンの既定の割り当てにある（§6.5、行 I1a・I2b）。ホバーを XY の最近傍にする
var hover = (HoverTool)view.Engine.Bindings.First(b => b.Tool is HoverTool).Tool!;
(hover.Mode, hover.Crosshair) = (HitMode.XY, HoverCrosshair.Both);

// 散布図: カテゴリで色分けし、地域ごとのファセット
var scatter = Plot.Create(points)
    .Point(x: px, y: py, p => p.ColorBy(category).Size(2).Opacity(0.6))
    .ScaleColor(Scale.Ordinal(Palettes.Tableau10))
    .FacetWrap(region, columns: 3)
    .Build();
```

- ビルダは `PlotSpec` を作るだけで、データに触れない
- エンコーディングの引数は `ColumnRef<T>` で型付けされ、`Geom` ごとに必要なチャネルが揃わなければビルドの時点で例外にする
- 拡張メソッドの形で Geom を足せる（`IGeom` の実装と組で配る）
- データ層の核（列の型、`PlotWorkerPool`・`MinMaxPyramid<T>`・`MinMax<T>`・`M4`・`M4Batch`、§3.3・§5.5.1）も公開する。行 S1（1e9 点の時系列をヘッドレスで描くサンプル）が G1 の `DataTable` より前に来るので、利用者とサンプルが列・ピラミッド・M4 を直接つなげる必要がある（オーナーの決定、2026-10-28）。ジェネリックの公開の型が NativeAOT のサンプルの大きさに与える分（`.cursor/rules/aot.mdc`）は、サンプルのできる S1 で最初に測る
- 色の型 `Color`（§5.2）は利用者の書く型なので公開する（`HyperPlot` 名前空間）。GPU の契約（`IGpuBackend`・`IRenderTarget`・`RenderTargetDescription`・`DepthFormat`・`GpuDeviceLostException`・`GpuFrameTime`・`FrameScope`、`HyperPlot.Rendering`）は「バックエンドが実装する契約」として、`HeadlessRenderer`（`HyperPlot.Rendering`、§7.5）は画像の出力とテストに使う型として、`GoldenImage`・`ImageTolerance`・`ImageDifference`・`ImageMismatchException`（`HyperPlot.Testing`、§10.1、行 S3）は利用者のテストが描いた画像を比べる型として、`RenderList`・`LineStyle`・`LineDash`（§5.1、行 R2）は S1 のサンプルが GoG の層より前に線を描く型として、`D3D11Backend`（`HyperPlot.Rendering.D3D11`、§5.3）は D3D11 のバックエンドとして公開する（行 R1）
- 行 G4 は、Geom の仕様（`StepLayerSpec`・`StepMode`・`AreaLayerSpec`・`BandLayerSpec`・`BarLayerSpec`・`RectLayerSpec`・`RuleLayerSpec`・`SegmentLayerSpec`・`ErrorBarLayerSpec`・`CustomLayerSpec`）、Geom を足す口（`IGeom`・`GeomRanges`・`GeomFrame`）、ビルダ（`PlotBuilder` の Geom のメソッド、`AreaBuilder`・`FillBuilder`）、`LayerSpec.Label`、`RenderList.DrawColumns` と `ColumnTrapezoid`（§5.1）を公開する（Issue #120）。`LineLayerSpec.Label` は基底に移る。行 G4 で書ける形は次のとおりで、これを `src/` と同じ設定のスクラッチでコンパイルした
- 行 G10 は、座標系の仕様（`CoordSpec`・`CartesianCoordSpec`・`Coord`、`PlotSpec.Coord`、`PlotBuilder.Coord`）、`GeomFrame.Flipped`・`Map`、`RenderList.DrawColumns` の向き（`ColumnAxis`）を公開する（Issue #136）。4×4 の変換の型は、行 K1 で公開する（Issue #431 の決定 11）
- 行 G11 は、polar の仕様（`PolarCoordSpec`・`PolarTheta`・`Coord.Polar`）、`GeomFrame.Polar`、`RenderList.DrawSectors` と `SectorTrapezoid` を公開する（Issue #145）
- 行 G7a は、仕様の線 `StrokeSpec`、名前つきの色 `Colors`、パレット `Palette`・`Palettes`、`Theme.Palette`、`GeomFrame.SeriesColor` を公開する（Issue #153）。線の Geom の `Style` の型は `LineStyle` から `StrokeSpec` に、塗りの `Fill` は `Color` から `Color?` に、`AreaBuilder.Outline` の引数は `StrokeSpec?` に替わる（仕様の型を直接書く使い手だけが影響を受ける）
- 行 G7b は、カテゴリの列 `CategoricalColumn`（`Column.Categorical`）、`CategoryRef`・`DataTable.Cat`、`BandScaleSpec`・`Scale.Band`・`ScaleSpecExtensions.WithTitle(BandScaleSpec, string?)`、`PlotBuilder.Bar(CategoryRef, …)`、`GeomFrame.BandX`・`BandWidth` を公開する（Issue #159）
- 行 G7c は、`LayerSpec.ColorBy`・`FillBy`、`PlotSpec.ScaleColor`、色のスケール（`ColorScaleSpec`・`OrdinalScaleSpec`・`SequentialScaleSpec`・`DivergingScaleSpec`、`Scale.Ordinal`・`Sequential`・`Diverging`、`ScaleSpecExtensions.WithTitle(OrdinalScaleSpec, string?)`）、色の写像（`ColorMap`・`ColorMaps`）、ビルダの `ColorBy`・`FillBy`・`PlotBuilder.ScaleColor`、`Theme.ColorBarThickness`・`ColorBarLength` を公開する（Issue #168）。行 G7c で書ける形は次のとおり（スクラッチでコンパイルした、§4.1）
- 行 R3a は、`PointLayerSpec`、`PointBuilder`、`PlotBuilder.Point`（§4.1）と、`HyperPlot.Rendering` の `MarkerStyle`、`RenderList.DrawMarkers`（§5.1）を公開する（Issue #431。この行は、行 R3f の設計で足した）
- 行 R3b1 は、`PointLayerSpec.Draw`・`DensityThreshold`・`DensityNorm`・`DensityMap`、`PointDraw`・`DensityNorm`、ビルダの `PointBuilder.Draw`・`Density` を公開する（Issue #462）。密度は、画像の命令（`DrawImage`、§5.1）で描くので、新しい描画の命令はない
- 行 R3c は、`HyperPlot.Interaction` の `SeriesHit.Count`（§6.3）を公開する（Issue #471）。ほかに公開の型は足さない
- 行 R3d1〜R3d3 は、公開の型も公開のメンバーも足さない（Issue #499）。カテゴリの密度の合成、エンコードの写しと GPU のバッファ、索引の保管庫は internal である
- 行 R3b2 は、機械の速さの倍率 `GpuTimeScale`（`double`、既定 1.0）を、`HyperPlot.Interaction` の `PlotEngine`、`HyperPlot.Rendering` の `HeadlessRenderer`、`HyperPlot.Wpf` の `HyperPlotView` の読み書きのプロパティとして公開した（§5.5.2 の「ほかの機械」、Issue #632 の 2026-11-28 の決定）。行 R3b4 は、`PlotEngine` と `HeadlessRenderer` のものを外し、バックエンドの tick の物（`FrameTick.GpuTimeScale`）に移した（下の行 R3b4）。`HyperPlotView` のものは、バックエンドの値を読み書きする形で残す。コンストラクタの引数にはせず、実行中に変えられる。層の仕様には置かない。書ける形:

  ```csharp
  view.GpuTimeScale = 2.0;            // 参照機（RTX 3060 Ti）の半分の速さの GPU。Auto の予測時間を 2 倍にして境目と比べる
  backend.Tick.GpuTimeScale = 2.0;    // 行 R3b4 から。ビューのないエンジンとレンダラーは、バックエンドに置く
  ```

- 行 R3b4 の GPU の先行（Issue #677 の 2026-11-29 の決定）は、`HyperPlot.Rendering` の `IGpuBackend.FramesInFlight`（`int`、読み取り専用、§5.2）と、`HyperPlot.Interaction` の `PlotEngine.LastFrameSkipped`（`bool`、読み取り専用、§7.1 の「tick を飛ばす」）を公開する。`HyperPlotView` と `HeadlessRenderer` には足さない（ビューは中で読み、ヘッドレスは tick を飛ばさない）。tick の決めは internal の状態で、公開しない（行 R3b4 から、tick の物の状態）

- 行 R3b4 は、`HyperPlot.Rendering` の `FrameTick`（バックエンドごとに 1 つの tick の物、§5.2・§8.4）と、その読み書きのプロパティ `GpuTimeScale`、`IGpuBackend.Tick`（`FrameTick`、読み取り専用）を公開し、`PlotEngine.RenderFrame` に省略できる引数 `TimeSpan? tick`（tick の印、§7.1・§8.4）を足す（Issue #710 の 2026-12-05 の決定）。`PlotEngine.GpuTimeScale` と `HeadlessRenderer.GpuTimeScale` を外す。`FrameTick` のほかの口（tick の番号と印、キャッシュのフレーム、飛ばす決め、1 tick の送り、読みの場所、計画のフレーム）は internal である。書ける形:

  ```csharp
  engine.RenderFrame(TimeSpan.FromTicks(renderings)); // 表示の tick の印。同じ値の呼び出しが 1 つの tick（WPF のビューは Dispatcher ごとの Rendering の回の番号）
  engine.RenderFrame();                               // 印なし。tick は呼ばれる順で見分け、飛ばさない
  ```

- 行 R3b4 は、`HyperPlot.Rendering` の `HeadlessRenderer.IsProvisional`（`bool`、読み取り専用）を公開する（Issue #742 の 2026-12-05 の決定 2。§5.5.2 の「ヘッドレス」の「待つ `Render` の印」、§7.5）。値は最後の `Render` の結果で、最初の `Render` の前は false、例外を投げた `Render` の後は前の値のままで、`Render(RenderList)` と `Clear` では変わらない（Issue #742 の決定 10）。印の変わりを知らせるイベントは足さない（決定 8）

- 行 R3b5 は公開の API を足さない。GPU のクロックを追う比（§5.5.2 の「クロックを追う比」）は `FrameTick` の internal の状態で、利用者の `GpuTimeScale` は今のまま残り、比と掛け合わせる（Issue #759 の決定 8・9）

- 行 R3e1 は、`PlotBuilder.Line(CategoryRef, …)`・`Step(CategoryRef, …)`・`Point(CategoryRef, …)` を公開する（Issue #800 の決定 1）。カテゴリの x の line・step のセルと、索引の道の番号の写しは internal である

- 行 R3f は、`PointLayerSpec.SizeBy`・`ShapeBy`、`PlotSpec.ScaleSize`・`ScaleShape`、`SizeScaleSpec`・`ShapeScaleSpec`、`Scale.Size`・`Scale.Shape`、`ScaleSpecExtensions.WithRange(SizeScaleSpec, float, float)`・`WithShapes(ShapeScaleSpec, …)`・`WithTitle(ShapeScaleSpec, string?)`、ビルダの `PointBuilder.SizeBy`・`ShapeBy`、`PlotBuilder.ScaleSize`・`ScaleShape`、`MarkerShape.Triangle`・`Diamond`・`X`、`HyperPlot.Rendering` の `RenderList.DrawMarkers` の点ごとの大きさと形を取る形（§5.1）を公開する（Issue #448）。書ける形:

  ```csharp
  Plot.Create(table)
      .Point(table.Col<double>("x"), table.Col<double>("y"),
          p => p.ColorBy(table.Cat("species")).ShapeBy(table.Cat("species")).SizeBy(table.Col<float>("mass")))
      .ScaleSize(Scale.Size(Scale.Linear().WithTitle("Mass")).WithRange(3, 20))
      .ScaleShape(Scale.Shape().WithShapes(MarkerShape.Circle, MarkerShape.Triangle, MarkerShape.X))
      .Build();
  ```

- 行 K1 は、`HyperPlot` の `Cartesian3DCoordSpec`（`Camera`・`BoxRatio`）・`Coord.Cartesian3D`・`Camera3D`・`Projection3D`・`PlotSpec.ScaleZ`・`PointLayerSpec.Z`・`LineLayerSpec.Z`・`PlotBuilder.ScaleZ` と 3 つの列を取る `PlotBuilder.Point`・`Line`、`HyperPlot.Rendering` の `Transform3D`・`DepthMode`・`RenderList.SetTransform`・`DrawPolyline3D`・`DrawMarkers3D`、`HyperPlot.Interaction` の `PanelView3D`・`ViewChange.TryGet3D`・`ViewProposal.TryGet3D`・`Set3D`・`ViewOperations.Rotate`・`OrbitTool`・`ViewAxes.Z`・`HitAreaKind.Panel3D`・`AxisZ`・`ViewCommand.ViewTop`・`ViewFront`・`ViewSide`・`ViewIsometric`・`LinkKinds.ViewZ`・`Camera`・`SeriesHit.Z` を公開する（§13.2 の「行 K1」・§13.8、Issue #509）。公開するのは、それぞれの使い手ができる行である（行の分け方は Issue #509 の決定 42）。行 K1a は `Camera3D`・`Projection3D`・`Transform3D` を internal で作り、`Transform3D` は行 K1b、`Camera3D` と `Projection3D` は行 K1c が公開する。書ける形（スクラッチでのコンパイルは、この設計の PR #520 の中で行う。Issue #509 の決定 26 で、決定 20 の「実装の Issue の前」を変えた）:

  ```csharp
  Plot.Create(table)
      .Coord(Coord.Cartesian3D(new Camera3D(-Math.PI / 4, 0.5, Projection3D.Perspective(Math.PI / 4))))
      .Point(table.Col<double>("x"), table.Col<double>("y"), table.Col<double>("z"), p => p.ColorBy(table.Cat("species")))
      .Line(table.Col<double>("x"), table.Col<double>("y"), table.Col<double>("z"))
      .ScaleZ(Scale.Linear().WithTitle("Depth"))
      .Build();
  ```

```csharp
// 行 G7c: センサーごとに分けた線と塗り、連続の色の rect
var lines = Plot.Create(data)
    .Line(data.Col<long>("t"), data.Col<float>("y"), l => l.ColorBy(data.Cat("sensor")).Width(1.5f))
    .Area(data.Col<long>("t"), data.Col<float>("y"), configure: a => a.FillBy(data.Cat("sensor")))
    .ScaleColor(Scale.Ordinal(Palettes.OkabeIto).WithTitle("Sensor"))
    .Build();

var heat = Plot.Create(data)
    .Rect(data.Col<long>("x0"), data.Col<long>("x1"), data.Col<float>("y0"), data.Col<float>("y1"), r => r.ColorBy(data.Col<double>("v")))
    .ScaleColor(Scale.Sequential(ColorMaps.Viridis, Scale.Log().WithDomain(1, 1000).WithTitle("Value")))
    .Build();
```

- 行 G8 は、`TextLayerSpec`、`PlotBuilder.Text` の 4 つの多重定義、`TextBuilder` を公開する（Issue #184）。行 G8 で書ける形は次のとおり（スクラッチでコンパイルした、§4.1）

```csharp
// 行 G8: 棒の上に値のラベル、散らばった点に名前のラベル
var bars = Plot.Create(data)
    .Bar(data.Cat("city"), data.Col<double>("sales"))
    .Text(data.Cat("city"), data.Col<double>("sales"), data.Col<double>("sales"), t => t.Align(TextAlign.Center, TextBaseline.Bottom).Offset(0, 4).Format(static (v, d, out n) => v.TryFormat(d, out n, "N0", CultureInfo.InvariantCulture)))
    .Build();

var names = Plot.Create(data)
    .Text(data.Col<double>("x"), data.Col<double>("y"), data.Cat("name"), t => t.ColorBy(data.Cat("group")).Size(10))
    .Build();
```

- 行 G9 は、ラスタ（`Raster`・`Raster<T>`）、`ImageLayerSpec`・`RasterExtent`・`RasterOrigin`・`RasterInterpolation`、`PlotBuilder.Image`・`ImageBuilder`、`IGpuBackend.Images` と常駐キャッシュ `ResidencyCache`（§5.2）を公開する（Issue #196）。行 G9 で書ける形は次のとおり（スクラッチでコンパイルした、§4.1）

```csharp
// 行 G9: 2 万 × 2 万の float のラスタ（メモリマップ）を、viridis の log の色で。RGBA の写真を 0..1 の矩形に
using var values = Column.MapFile<float>("field.f32");
var field = Raster.Of(values, width: 20_000);
var heat = Plot.Create(DataTable.Create().Build())
    .Image(field, i => i.Extent(0, 200, 0, 200).Interpolation(RasterInterpolation.Bilinear))
    .ScaleColor(Scale.Sequential(ColorMaps.Viridis, Scale.Log().WithTitle("Field")))
    .Build();

var pixels = Column.Wrap(File.ReadAllBytes("photo.rgba"));
var photo = Plot.Create(DataTable.Create().Build())
    .Image(Raster.Rgba(pixels, width: 640), i => i.Extent(0, 1, 0, 0.75).Opacity(0.8))
    .Build();
```

- 行 G5a は、`PositionSpec` と `IdentityPositionSpec`・`StackPositionSpec`・`FillPositionSpec`・`DodgePositionSpec`、`Position`、`LayerSpec.Position`、`FillBuilder`・`AreaBuilder`・`LineBuilder` の `Position`、`PlotBuilder.ErrorBar(CategoryRef, …)`・`VRule(CategoryRef, …)` を公開する（Issue #204）。行 G5a で書ける形は次のとおり（スクラッチでコンパイルした、§4.1）

```csharp
// 行 G5a: 地域で色を分けた売上の積み上げ（既定）、四半期ごとに並べた棒と誤差の棒、センサーの area の 100 % の積み上げ
var stacked = Plot.Create(data)
    .Bar(data.Cat("city"), data.Col<double>("sales"), configure: b => b.ColorBy(data.Cat("region")))
    .Build();

var dodged = Plot.Create(data)
    .Bar(data.Cat("city"), data.Col<double>("mean"), configure: b => b.ColorBy(data.Cat("quarter")).Position(Position.Dodge(0.1)))
    .ErrorBar(data.Cat("city"), data.Col<double>("low"), data.Col<double>("high"), configure: e => e.ColorBy(data.Cat("quarter")).Position(Position.Dodge(0.1)))
    .Build();

var shares = Plot.Create(data)
    .Area(data.Col<long>("t"), data.Col<float>("load"), configure: a => a.FillBy(data.Cat("sensor")).Position(Position.Fill))
    .ScaleX(Scale.Time())
    .Build();
```

- 行 G5b は、`StatSpec` と `BinStatSpec`・`CountStatSpec`・`SummaryStatSpec`、`BinOutput`、`SummaryOp`・`SummaryKind`、`IStat`、`Stat`、`LayerSpec.Stat`、`PlotBuilder.Histogram`・`Count`・`Summary`・`SummaryRange` を公開し、step・area・bar の `Y` の `required` を外す（Issue #214）。行 G5b で書ける形は次のとおり（スクラッチでコンパイルした、§4.1）

```csharp
// 行 G5b: センサーごとに積んだ値のヒストグラム、都市ごとの件数、都市ごとの平均と四分位の範囲、利用者の Stat
var histogram = Plot.Create(data)
    .Histogram(data.Col<float>("load"), Stat.Bin(maxBins: 20), b => b.ColorBy(data.Cat("sensor")))
    .Build();

var counts = Plot.Create(data)
    .Count(data.Cat("city"))
    .Build();

var spread = Plot.Create(data)
    .Summary(data.Cat("city"), data.Col<double>("sales"))
    .SummaryRange(data.Cat("city"), data.Col<double>("sales"), SummaryOp.Quantile(0.25), SummaryOp.Quantile(0.75))
    .Build();

var squares = Plot.Create(data)
    .Summary(data.Cat("city"), data.Col<double>("sales"), SummaryOp.Custom(new SumOfSquares()))
    .Build();

sealed class SumOfSquares : IStat
{
    public int StateLength => 1;
    public void Fold(ReadOnlySpan<double> values, Span<double> state) { foreach (var v in values) { state[0] += v * v; } }
    public void Merge(ReadOnlySpan<double> other, Span<double> state) => state[0] += other[0];
    public double Result(ReadOnlySpan<double> state) => state[0];
}
```

- 行 G5c は、`DensityStatSpec`・`SmoothStatSpec`・`Bin2DStatSpec`、`Stat.Density`・`Smooth`・`Bin2D`、`PlotBuilder.Density`・`Smooth`・`Bin2D` を公開し、`BinOutput` を `StatOutput` に改名し、line の `Y` と rect の 4 つのチャネルの `required` を外す（Issue #222）。行 G5c で書ける形は次のとおり（スクラッチでコンパイルした、§4.1）

```csharp
// 行 G5c: センサーごとの密度の線、積んだ密度の area、ノイズのある系列の移動平均、2 つの値の 2D のヒストグラム
var densities = Plot.Create(data)
    .Density(data.Col<float>("load"), configure: b => b.ColorBy(data.Cat("sensor")))
    .Build();

var stacked = new PlotSpec
{
    Data = data,
    Layers = [new AreaLayerSpec { X = data.Col<float>("load"), Stat = Stat.Density(output: StatOutput.Count), FillBy = data.Cat("sensor").ToColumnRef() }],
};

var smoothed = Plot.Create(data)
    .Line(data.Col<long>("time"), data.Col<float>("load"), b => b.Color(Colors.Gray))
    .Smooth(data.Col<long>("time"), data.Col<float>("load"), window: TimeSpan.FromHours(1).Ticks)
    .ScaleX(Scale.Time())
    .Build();

var heatmap = Plot.Create(data)
    .Bin2D(data.Col<float>("load"), data.Col<float>("temperature"), Stat.Bin2D(Stat.Bin(maxBins: 40), Stat.Bin(maxBins: 30)))
    .ScaleColor(Scale.Sequential(ColorMaps.Viridis))
    .Build();
```

- 行 G6a は、`AxisSide`、`ContinuousScaleSpec.Side`・`SecondaryAxis`、`BandScaleSpec.Side`、`SecondaryAxisSpec`、`ScaleSpecExtensions.WithAxisSide`・`WithSecondaryAxis`、`PlotSpec.ScaleX2`・`ScaleY2`、`LayerSpec.SecondaryX`・`SecondaryY`、`PlotBuilder.ScaleX2`・`ScaleY2`、層のビルダの `SecondaryX`・`SecondaryY` を公開する（Issue #230）。行 G6a で書ける形は次のとおり（スクラッチでコンパイルした、§4.1）

```csharp
// 行 G6a: 左の y に温度、右の y に湿度（独立したスケール）、温度の軸の右に華氏の目盛り（変換の軸）の 2 つの図
var twoUnits = Plot.Create(data)
    .Line(data.Col<long>("time"), data.Col<float>("temperature"), b => b.Label("Temperature"))
    .Line(data.Col<long>("time"), data.Col<float>("humidity"), b => b.Label("Humidity").SecondaryY())
    .ScaleX(Scale.Time().WithAxisSide(AxisSide.Top))
    .ScaleY(Scale.Linear().WithTitle("°C"))
    .ScaleY2(Scale.Linear().WithDomain(0, 100).WithTitle("%"))
    .Build();

var fahrenheit = Plot.Create(data)
    .Line(data.Col<long>("time"), data.Col<float>("temperature"))
    .ScaleX(Scale.Time())
    .ScaleY(Scale.Linear().WithTitle("°C").WithSecondaryAxis(new Fahrenheit(), "°F"))
    .Build();

sealed class Fahrenheit : IScale
{
    public void Forward(ReadOnlySpan<double> values, Span<double> destination) { for (var i = 0; i < values.Length; i++) { destination[i] = (values[i] * 1.8) + 32; } }
    public void Inverse(ReadOnlySpan<double> values, Span<double> destination) { for (var i = 0; i < values.Length; i++) { destination[i] = (values[i] - 32) / 1.8; } }
}
```

- 行 G6b は、`FacetSpec`・`FacetWrapSpec`・`FacetGridSpec`・`FacetScales`・`Facet`、`PlotSpec.Facet`、`PlotBuilder.FacetWrap`・`FacetGrid` を公開する（Issue #238）。行 G6b で書ける形は次のとおり（スクラッチでコンパイルした、§4.1）

```csharp
// 行 G6b: 地域ごとの売上の線を 3 列に、年と店の組ごとのヒストグラムを y を free にして格子に
var regions = Plot.Create(data)
    .Line(data.Col<long>("time"), data.Col<float>("sales"))
    .FacetWrap(data.Cat("region"), columns: 3)
    .Build();

var shops = Plot.Create(data)
    .Histogram(data.Col<float>("price"))
    .FacetGrid(rows: data.Cat("year"), columns: data.Cat("shop"), scales: FacetScales.FreeY)
    .Build();
```

- 行 G6c は、`FigureSpec`・`ConcatFigureSpec`・`GridFigureSpec`・`FigureCell`・`Figure` と、`HeadlessRenderer.Render(FigureSpec)` を公開する（Issue #254）。行 G6c で書ける形は次のとおり（スクラッチでコンパイルした、§4.1）
- 行 I1c は、`RenderList.DrawText(ReadOnlySpan<char>, …)`・`TextEngine.Measure(ReadOnlySpan<char>, …)`・`ShapedText` の使い回しの口（引数のないコンストラクタと `Set`）を公開し、`ITextBackend.Shape` を span を受けて `ShapedText` に書く形に変える（§5.1・§5.6、Issue #266）
- 行 I1a は、`HyperPlot.Interaction` の `PlotEngine`（§7.1）、入力（`PointerEvent`・`WheelEvent`・`KeyEvent`・`GestureEvent` とその列挙 `PointerEventKind`・`PointerButtons`・`PointerKind`・`KeyEventKind`・`PlotKey`・`ModifierKeys`・`GestureKind`、§6.1）、ビュー（`PanelView`・`PanelView2D`・`ViewRange`・`PanelId`・`ViewAxes`・`ViewOperations`・`IViewConstraint`・`ViewProposal`・`AutoRangeY`・`ViewChange`・`ViewChangeReason`・`ViewChangedHandler`、§6.2）、場所（`HitArea`・`HitAreaKind`、§6.3）、ツールと割り当て（`IPlotTool`・`ToolContext`・`ToolResult`・`InputBindings`・`InputBinding`・`InputGesture`・`InputGestureKind`・`ViewCommand`・`PanTool`・`RectangleZoomTool`・`WheelZoomTool`・`InteractionOptions`、§6.5）を公開する。`HyperPlot.Testing` は `InputScript`・`ScriptPoint`・`InputReplay`（§6.6）を足す。行 I1b は型を足さない（Issue #266）。`ViewAxes` に値 `X2`・`Y2`・`All` を足した（Issue #278）
- 行 I2a は、`HyperPlot.Interaction` の `PlotEngine.HitTest`、`SeriesHit`、`HitMode`（§6.3）を公開する（Issue #337）
- 行 I2b は、`HyperPlot.Interaction` の `HoverTool`、`HoverCrosshair`、`TooltipFormatter`、`PlotEngine.Hover`・`HoverChanged`、`InputGestureKind.Move`・`InputGesture.Move`（§6.5）、`PointerEventKind.Leave`（§6.1）と、§5.2 のバックエンドの層の口 `IGpuBackend.Copy`・`DeviceGeneration` を公開する（Issue #347、行 I2b の実装 Issue #351）
- 行 I3a は、`HyperPlot.Interaction` の `Selection`・`Selection2D`・`SelectionKind`・`SelectionTool`・`RowSelection`、`ViewCommand.ClearSelection`、`PlotEngine.Selection`・`SelectionChanged`・`Select`・`ClearSelection`・`SelectedRowsAsync` を公開する（§6.4、Issue #364）
- 行 I3b は、`HyperPlot.Interaction` の `LinkGroup`・`LinkKinds`・`LinkMember`・`LinkGroups`、`PlotEngine.Links` を公開する（§6.4、Issue #373）
- 行 I4a は、`HyperPlot` の `PlotSpec.Subtitle`・`Caption`・`Annotations`、`PlotBuilder.Subtitle`・`Caption`・`Annotate`、`Theme.SubtitleSize`・`CaptionSize`、`AnnotationSpec`・`LineAnnotationSpec`・`RectAnnotationSpec`・`TextAnnotationSpec`・`MarkerAnnotationSpec`・`Annotation`・`AnnotationCoord`・`AnnotationValue`・`AnnotationPoint`・`MarkerShape`（§4.1）と、`HyperPlot.Interaction` の `AnnotationTool`、`HitAreaKind.Annotation`・`HitArea.Annotation`、`PlotEngine.Annotation`・`AnnotationChanged`（§6.3・§6.5）を公開する（Issue #382）。ビルダは `Subtitle(string?)`・`Caption(string?)`・`Annotate(AnnotationSpec)`（null は `ArgumentNullException`、足す順が描く順）
- 行 I4b は、`HyperPlot.Interaction` の `MeasureTool`・`MeasureKind`・`Measurement`・`Measurement2D`・`SeriesStatistics`・`MeasureFormatter`、`ViewCommand.ClearMeasurement`、`PlotEngine.Measurement`・`MeasurementChanged`・`Measure`・`ClearMeasurement`・`Statistics` を公開する（§6.5、Issue #390）
- 行 C4a は、`HyperPlot` の `AppendableTable`・`AppendableTableBuilder`・`AppendBatch`（§3.5）と、`HyperPlot.Interaction` の `PlotEngine.DrawsAppendableTable`・`CheckRows`（§7.1）を公開する
- 行 C4b は、`HyperPlot.Interaction` の `XFollow`、`ViewOperations.SetFollow`・`GetFollow`・`IsFollowing`・`StopFollowing`、`PlotEngine.FullRange`・`FullRangeChanged`（§6.2）を公開する
- 行 R3g は、`HyperPlot` の `LineLayerSpec.Group`・`StepLayerSpec.Group`・`LineBuilder.Group` を公開する（§4.1、Issue #846）。Issue #866 は、`HoverTool.Mode` の型を `HitMode?` に変える（§6.5、Issue #840 の決定 19）

```csharp
// 行 C4a: 別のスレッドが追記する表を描く
using var log = AppendableTable.Create()
    .AddUniform("t", start: 0.0, step: 1e-3)            // 行数と一緒に伸びる
    .Add<float>("ch1")
    .Build();
var t = log.Table.Col<double>("t");
var ch1 = log.Table.Col<float>("ch1");
var plot = Plot.Create(log.Table).Line(x: t, y: ch1).Build();

// 計測のスレッド。追記するだけでよく、描画を呼ばない
void OnSamples(ReadOnlySpan<float> samples)
{
    using var batch = log.BeginAppend(samples.Length);
    batch.Write(ch1, samples);
    batch.Commit();                                     // ここから次のフレームが描く
}

// UI のスレッド（HyperPlotView が画面の更新ごとに行う）
engine.SetPlot(plot);
if (engine.CheckRows())
{
    engine.RenderFrame();
}
```

- 行 W1a は、`HyperPlot.Wpf` の `HyperPlotView`（§7.2）、`HyperPlot.Rendering.D3D11` の `D3D11SharedSurface`・`D3D11ReadbackSurface` と、`D3D11Backend.Create` の引数 `adapterLuid` と `D3D11Backend.AdapterLuid`（§7.2）、`PlotEngine.Target`・`PlotEngine.Resize`（§7.1）を公開する。行 W1b1 は `PlotEngine.IsProvisional`・`ProvisionalChanged`・`WorkFailed` と `WorkFailure`・`WorkFailedHandler`（§7.1）と `D3D11SharedSurface.HasUnread`（§7.2）を、行 W1c は `PlotEngine.Describe`（§7.1）を公開する（Issue #282・#291）

```csharp
// 行 G6c: 3 つのプロットを 2 列に並べた図と、上の段を 2 列にまたがせた格子の図
var side = Figure.Concat(2, temperature, humidity, pressure) with { Title = "Weather" };

var grid = Figure.Grid(
    2,
    3,
    Figure.Cell(overview, 0, 0, columnSpan: 2),
    Figure.Cell(histogram, 0, 2),
    Figure.Cell(regions, 1, 0),
    Figure.Cell(detail, 1, 1)
);
renderer.Render(grid);
```

```csharp
// 行 G4: 帯と平均の線、棒、誤差の棒、閾値の横線
using var mean = Column.MapFile<float>("mean.f32");
using var low = Column.MapFile<float>("low.f32");
using var high = Column.MapFile<float>("high.f32");
var table = DataTable.Create()
    .Add("t", Column.Uniform(start: 0.0, step: 1.0, length: mean.Length))
    .Add("mean", mean)
    .Add("low", low)
    .Add("high", high)
    .Build();
var t = table.Col<double>("t");
var plot = Plot.Create(table)
    .Band(t, table.Col<float>("low"), table.Col<float>("high"), a => a.Fill(new Color(31, 119, 180, 64)).Label("range"))
    .Step(t, table.Col<float>("mean"), StepMode.Middle, l => l.Color(new Color(31, 119, 180, 255)).Label("mean"))
    .ErrorBar(t, table.Col<float>("low"), table.Col<float>("high"), capWidth: 4)
    .Build();

using var backend = D3D11Backend.Create();
using var renderer = new HeadlessRenderer(backend, 1280, 720);
renderer.Render(plot);
```

- 行 G3 は、テーマ `Theme`（§4.7）、目盛りの書式の口 `TickFormatter`・`TimeTickFormatter`・`TimeInterval`、`ScaleSpecExtensions.WithTitle`（§4.1）、`PlotSpec.Title`・`PlotSpec.Theme`・`LineLayerSpec.Label`・`ContinuousScaleSpec.Title`・`ContinuousScaleSpec.Nice`・各スケールの `TickFormat`、`PlotBuilder.Title`・`PlotBuilder.Theme`・`LineBuilder.Label`、塗りつぶしの `RenderList.DrawRect`（§5.1）、`HeadlessRenderer` の倍率 `Scale`（§7.5）を公開する（Issue #111）。行 G3 で書ける形は次のとおりで、これを `src/` と同じ設定のスクラッチでコンパイルした

```csharp
// 行 G3: 軸・タイトル・凡例のある 2 系列を、ライトとダークで描く
using var ch1 = Column.MapFile<float>("ch1.f32");
using var ch2 = Column.MapFile<float>("ch2.f32");
var start = (new DateTime(2026, 1, 1) - DateTime.UnixEpoch).Ticks * 100;   // Unix 起点からの ns
var table = DataTable.Create()
    .Add("t", Column.UniformInteger(start: start, step: 1_000_000, length: ch1.Length))   // 1 ms ごと
    .Add("ch1", ch1)
    .Add("ch2", ch2)
    .Build();
var t = table.Col<long>("t");
var plot = Plot.Create(table)
    .Line(x: t, y: table.Col<float>("ch1"), l => l.Color(new Color(31, 119, 180, 255)).Label("ch1"))
    .Line(x: t, y: table.Col<float>("ch2"), l => l.Color(new Color(255, 127, 14, 255)).Dash(new LineDash(4, 2)).Label("ch2"))
    .ScaleX(Scale.Time(TimeUnit.Nanoseconds).WithTitle("Time"))
    .ScaleY(Scale.Linear().WithTitle("Value [V]") with { Nice = true })
    .Title("Two channels")
    .Build();

using var backend = D3D11Backend.Create();
using var renderer = new HeadlessRenderer(backend, 1280, 720, scale: 1.5f);   // 150 %
renderer.Render(plot);                                  // 背景もテーマで塗る（§4.6）
renderer.Render(plot with { Theme = Theme.Dark });      // 見た目だけが変わったので、M4 は引き直さない（§4.8）
```

- 行 T1 は、テキストの型（`HyperPlot.Rendering` の `TextStyle`・`FontWeight`・`TextAlign`・`TextBaseline`・`TextRotation`・`TextMetrics`・`TextEngine`・`ITextBackend`・`ShapedText`・`PlacedGlyph`・`TextLine`・`GlyphBox`）と、`RenderList.DrawText`・`IGpuBackend.Text`・`HeadlessRenderer.MeasureText` を公開する（§5.6、Issue #103）。`ITextBackend` とその型は、`IGpuBackend` と同じく「バックエンドが実装する契約」である
- 行 G2 は、位置のスケールの型（`ContinuousScaleSpec`・`LogScaleSpec`・`SymlogScaleSpec`・`PowScaleSpec`・`TimeScaleSpec`・`TimeUnit`・`TransformScaleSpec`、§4.1）と、変換を足す口 `IScale`（§4.2、要件 N-6）を公開する（Issue #94）。`LinearScaleSpec` は基底が `ContinuousScaleSpec` に変わり、`Zero`・`Reverse`・`Clamp` を持つ
- 行 D2 は、M4 の原点の型 `ScaleOrigin`（§5.5.1）と、整数の等間隔の列の口 `Column.UniformInteger`・`UniformColumn.IsInteger`・`UniformColumn.TryGetInteger`（§3.1）を公開する（Issue #11）。`M4.Extract`・`M4Batch`・`PlotWorkerPool.Extract` はもともと公開で、引数に `ScaleOrigin` が加わる
- 行 G1 は、表（`DataTable`・`DataTableBuilder`・`ColumnRef`・`ColumnRef<T>`、§3.1）と、仕様とビルダ（`SpecId`・`SpecNode`・`PlotSpec`・`LayerSpec`・`LineLayerSpec`・`ScaleSpec`・`LinearScaleSpec`・`Scale`・`Plot`・`PlotBuilder`・`LineBuilder`、§4.1）を公開する。上の例は将来の形で、`Colors.Blue`（名前つきの色、G7）と `.WithTitle`（G3）、`.Interact`（I1）、`.Point`（R3a）と `.ScaleColor`（G7）、`.FacetWrap`（G6b）、`view.Spec`（W1a）は、それを作る行で足す。行 G1 で書ける形は次のとおりで、これを `src/` と同じ設定のスクラッチでコンパイルした（Issue #76、PR #77）

```csharp
// 行 G1: 表から線のプロットを宣言し、ヘッドレスで描く
using var ch1 = Column.MapFile<float>("ch1.f32");
var table = DataTable.Create()
    .Add("t", Column.Uniform(start: 0.0, step: 1e-6, length: ch1.Length))
    .Add("ch1", ch1)
    .Build();
var plot = Plot.Create(table)
    .Line(x: table.Col<double>("t"), y: table.Col<float>("ch1"), l => l.Color(new Color(31, 119, 180, 255)).Width(1))
    .ScaleY(Scale.Linear().WithDomain(-1, 1))
    .Build();

using var backend = D3D11Backend.Create();
using var renderer = new HeadlessRenderer(backend, 1920, 1080);
renderer.Clear(new Color(255, 255, 255, 255));
renderer.Render(plot);                                  // 索引ができるのを待って描く（§4.8）
var thicker = plot with { Layers = [((LineLayerSpec)plot.Layers[0]) with { Style = new LineStyle(new Color(0, 0, 0, 255), 2) }] };
renderer.Render(thicker);                               // 見た目だけが変わったので、記録し直すだけ（§4.8 の差分）
```

## 5. 描画層

### 5.1 描画 IR

Core はフレームごとに、層（§5.4）ごとの `RenderList` を作る。`RenderList` は GPU の資源をハンドルで指すコマンドの並びで、再利用するバッファに書く（フレームの経路でアロケーションしない）。

| コマンド | 内容 |
| --- | --- |
| `SetClip` / `SetTransform` | パネルの矩形、スケールの空間からクリップ空間への 4×4 の変換（§3.6）。公開の値（下の `Transform3D`）は倍精度の行列と、`long` の原点と `double` の差の組の起点で持ち、GPU には行列を倍精度で組んでから `float` にして渡す。2D では z を使わない。行 R2 は `SetClip` だけを持ち、座標は物理画素である。`SetTransform` は、行 K1 で足す。`SetTransform(in Transform3D)` は倍精度の 4×4・起点（`long` の原点と `double` の差の組 3 つ）・パネルの矩形を持つ値を受け、それより後の 3 成分のコマンドだけに当たる（§13.2 の「行 K1」、Issue #509 の決定 2・24）。行 R3a の常駐の点は、internal の命令が自分のセルの表を持つ（Issue #431 の決定 11）。行 G1 の線と行 G4 の Geom は、CPU が倍精度で画素まで計算するので（§3.6・§5.5.3）使わない（Issue #76、#120） |
| `DrawPolyline` | 折れ線。線分のインスタンスに展開する（アンチエイリアス・太さ・破線、行 R2。結合は丸・マイター・面取り、端は丸・平ら・四角、破線は 8 区間まで、行 R4） |
| `DrawMarkers` | 点のインスタンス（形・大きさ・色）。点 1 つを 1 個の四角にして、ピクセルシェーダが形を切り抜く（行 R3a。行 R3f から点ごとの大きさと形、下の「マーカー」） |
| `DrawRects` | 矩形のインスタンス（棒・タイル・背景・選択範囲）。行 G3 は塗りつぶしの `DrawRect` を足す（パネルの背景、§4.6） |
| `DrawColumns` | 画素列ごとの台形のインスタンス（area・band の塗り、行 G4、§5.5.3） |
| `DrawSectors` | 極座標の台形のインスタンス（polar の bar・rect・area・band の塗り、行 G11、§4.4） |
| `DrawImage` | ラスタ（画像の Geom、行 G9）と、散布の密度タイル（行 R3b1、§5.5.2 の「行 R3b1 の密度と切り替え」）。タイルごとに、常駐キャッシュの場所・画面の 4 つの角・タイルの中のテクセルの範囲・読み方（nearest か bilinear）・色の写し（数なら変換の種類と定数・domain・色の表の場所、RGBA なら なし）・`Opacity` を記録する。まだ GPU にない面とタイルも、場所を −1 にして記録し、何も描かない（§8.5 の決まり 2、Issue #711。下の「常駐の点」と同じ）。行 G9 では internal（独自 Geom から画像を描く口は、使い手が出てから公開する） |
| `DrawText` | 文字列・位置・`TextStyle`。描くときにバックエンドが整形し、アトラスのグリフを並べる（§5.6、行 T1） |
| `DrawPolyline3D` / `DrawMarkers3D` | 3 成分の折れ線と点（行 K1、§13.2 の「行 K1」）。位置は `SetTransform` の起点（原点と差の組）からの差の `Vector3` で、深度のモード（`DepthMode`）を毎回受ける。2D の記録と別の構造体に入れる |

- **3D への備え**: 深度のモード（なし・検査・検査と書き込み）は、位置が 3 成分のコマンドだけが持つ。位置が 3 成分のインスタンスは、2 成分のものとは別の記録の形（別のストリーム）に入れる。2D のコマンドはいつも深度「なし」で、記録に深度の欄を持たない。1 つの記録に使わない z も深度の欄も持たせないので、2D のマークの記録は大きくならない。v1 のコマンドはすべて 2D で、2 成分の記録を使う。3 成分のコマンドと記録のストリームは、深度のモードと一緒に行 K1 で足す（§13、不変条件 12、Issue #469、Issue #470 の決定 5）。行 K1 の形は `DrawPolyline3D`・`DrawMarkers3D` と `DepthMode { None, Test, TestWrite }`（既定値なし）である（§13.2 の「行 K1」、Issue #509 の決定 3）。3D のパネルに 2D のマーク（注釈など）を深度付きで置く要件があるかは、行 K1 の残り（§13.8）で要件から確かめる（Issue #509 の「次の巡」。行 K0a から移した）
- **常駐キャッシュ**（行 G9 から。GPU にデータを置き続ける最初の行。行 R3 の予定だったが、ラスタのタイルが先に要るので行 G9 で作り、行 R3a が生の点のページで、行 R3b1 が密度タイルでそれを使う、Issue #196）: GPU に置くもの（ラスタのタイル、生の点のチャンク、密度タイル、色の表）は Core の `ResidencyCache` が、バイトの予算と LRU で管理する（§5.2。グリフのアトラスは行 T1 の `TextEngine` が持つまま）。資源は「何から作ったか」（列・チャンク・版）を記述子として持ち、GPU 側が失われても Core の状態から作り直せる（不変条件 10、要件 N-9）
  - **密度タイル**（行 R3b1、Issue #462）: 密度タイルは、ラスタのタイルと同じ `float32` のプール（`R32_FLOAT` の 258 × 258 の面）に置く。1 面は索引の密度タイル（§3.4、256 × 256 のビン）1 つで、ビンの数を `float` に写す（2^24 を超える数は丸まるが、色の写像には足りる）。縁の 1 テクセルは 0 にする（最近傍で読むので、隣のタイルの値は要らない）。鍵は、ラスタのタイルの鍵と別の種類で、索引、索引の版、タイルの水準と符号。予算（256 MB）と 1 フレームの送り（4 MB、面なら 15 枚）は、ほかのプールと分け合う（オーナーの決定、2026-11-13、Issue #462 の決定 25）。1,920 × 1,080 の画面にかかるタイルは 50 枚ほど（13 MB）で、全部が常駐するまで、常駐しているタイルだけを描いて暫定の印を立てる。粗い密度（`CoarseDensity`、水準 8 の 256 × 256）も、同じ形の 1 枚として置く
  - **生の点のページ**（行 R3a）: キャッシュは、タイルの 2 つのプールに続けて、点のページのプールを持つ。ページは、索引の Morton 順の写しの 65,536 点の並び（最後のページは残りの点）で、1 点が 12 バイト（セルの中の x と y の位置の整数と、セルの番号。§5.5.2 の「常駐のセルとページ」）、ページ 1 つが 786,432 バイトである。最後のページも、残りの点だけの大きさである。ページの中の点は、写しの順ではなく、決まった歩幅で並べ替えて置く（§5.5.2 の「ページの中の並び」）。鍵は、索引、索引の版、ページの番号。バックエンドは、ページごとに 1 つの構造化バッファを、その点の数の大きさで作る（書き換えないバッファ。キャッシュが手放したページのバッファは、次のフレームの送りの前に解放する）。予算（256 MB）は中身のバイトで数え、3 つのプールで分け合う。1 フレームに送る量の上限（`FrameUpload`、4 MB）もタイルと分け合い、点だけなら、全部の点のページで 1 フレームに 5 ページである（行 R3b2 から、間引いたページはそのバイトで数える）。セルの表（部分ごと、毎フレーム。1 つ 24 バイト）は、予算と上限に数えない動的なバッファである。行 R3b2 から、予算を超える `Points` の層のページは、各ブロックの先頭の、段に切り下げた割合の点だけを持ち、キャッシュは場所ごとにその段を覚える（予算と追い出しは、持っている先頭のバイトで数える。§5.5.2 の「`Points` と予算」）。行 R3b2 から、ページの中の並べ替えはブロックごとで、ページの点は写しを読むワーカーが並べ替えてステージングに置き、予算は点のページ・密度タイル・ラスタのタイルで 1 つの LRU として使う。セルの数には、層の合計で 131,072 個の上限を置く。セルの表は、行 R3b2 でも予算と `FrameUpload` に数えない（§5.5.2 の「行 R3b2 の重なりと予算」）。失われた装置の後は、ほかの資源と同じく Core の状態から送り直す（不変条件 10）
  - **エンコードのページ**（行 R3d2、Issue #499 の決定 6）: エンコードの列を持つ点の層は、点のページと同じ番号のエンコードのページ（1 点 4 B、65,536 点で 262,144 B）を持つ。鍵は、索引のスナップショットの代わりにエンコードのスナップショット（`PointEncodingSnapshot`。値かスケールの値の版ごとに別の物）を使い、ページの番号、ブロックの点の数、かき混ぜた頭の割合は点のページと同じである。CPU 側の置き場（読みの写しと送りの段）は、点のものとは別に、同じページ数だけ持つ。点のページの置き場に混ぜると、1 フレームに 3 組ほどしか送れない。予算と 1 フレームの送りは点のページと分け合い、点とエンコードの組なら 1 フレームに 4 組である。点のページを描くのは、そのエンコードのページも常駐しているときだけで、足りない間は暫定の印を立てる（§5.5.2 の「行 R3d2 のエンコードの列」）。描く命令 `ResidentMarkerRun` は、`Codes`（エンコードのスロット、色の表の行、`Reverse`、直径の両端、不透明度）を持つ。`Codes` のない命令は、行 R3a の頂点シェーダとピクセルシェーダをそのまま使う
  - **平均の色の面**（行 R3d2）: 数の色の密度のタイルは、色の面と同じ RGBA（1 画素 4 B、258 × 258）のプールの面に、1 ビン 32 bit で持つ。ビット 0〜7 が平均の色の番号、8〜30 が、`float32` で表した点の数の指数 8 bit と仮数の上位 15 bit（下の 8 bit は切り捨て、相対の誤差は 2^-15 未満）、31 が `Reverse` の境の印（§5.5.2 の「4 B の割り当て」）である。シェーダが 4 つのバイトを組み直す。命令のページの番号は `ImagePlan.MeanPages`（2,048）から始まり、このページだけを読むピクセルシェーダを使う。番号は面を作るときに CPU が平均から求め、写像と `Reverse` の変更では面を送り直さない。domain が変わったら面を作り直す。描く点の数だけの面（色の列のない層）は、密度の面と同じ `R32_FLOAT` のプールに入る
- バックエンドは記述子に従って資源を作り、コマンドを描くだけで、どのデータを置くかは決めない

**折れ線（行 R2）**: 公開の `RenderList` に、線を描く命令を記録する。GoG の層（行 G1）より前の行 S1 のサンプルも、これで M4 の線を描く（オーナーの決定、2026-10-28、Issue #42）。

```csharp
namespace HyperPlot.Rendering;                // Core

public enum LineJoin { Round, Miter, Bevel }    // 行 R4。既定 Round
public enum LineCap { Round, Butt, Square }     // 行 R4。既定 Round

public readonly record struct LineDash          // 物理画素、線に沿った長さ
{
    public const int MaxIntervals = 8;                               // 行 R4
    public LineDash(float on, float off, float offset = 0);          // オン・オフ 1 組
    public static LineDash Of(params ReadOnlySpan<float> intervals);  // 行 R4。1〜8 個。奇数個は 2 回繰り返す
    public int Count { get; }                                        // 区間の数（偶数）
    public float this[int index] { get; }                            // 偶数番がオン、奇数番がオフ
    public float Offset { get; init; }
    public float Period { get; }                                     // 区間の和
}

public readonly record struct LineStyle(Color Color, float Width, LineDash? Dash = null)   // Width は物理画素
{
    public LineJoin Join { get; init; }                              // 行 R4
    public LineCap Cap { get; init; }                                // 行 R4
    public float MiterLimit { get; init; } = 4;                      // 行 R4。マイターの長さ / 太さの上限
}

public sealed class RenderList
{
    public void Clear();                                   // 命令を消し、切り抜きを描画先の全体に戻す。バッファは残す
    public void SetClip(int x, int y, int width, int height);   // 整数の画素の矩形
    public void ResetClip();                               // 描画先の全体
    public void DrawPolyline(ReadOnlySpan<Vector2> points, in LineStyle style);   // 物理画素
    public void DrawText(string text, Vector2 position, in TextStyle style);      // 行 T1、§5.6。物理画素
    public void DrawText(ReadOnlySpan<char> text, Vector2 position, in TextStyle style);   // 行 I1c。文字をリストの置き場に写す
    public void DrawRect(float x, float y, float width, float height, Color color);   // 行 G3。物理画素、塗りつぶし
    public void DrawColumns(ReadOnlySpan<ColumnTrapezoid> columns, Color color, ColumnAxis axis = ColumnAxis.Vertical);
                                                            // 行 G4。物理画素、塗りつぶし。axis は行 G10
    public void DrawSectors(ReadOnlySpan<SectorTrapezoid> sectors, Vector2 center, Color color);
                                                            // 行 G11。center は物理画素、塗りつぶし
}

public readonly record struct ColumnTrapezoid(float Left, float Right, float TopLeft, float TopRight, float BottomLeft, float BottomRight);

public readonly record struct SectorTrapezoid(float From, float To, float OuterFrom, float OuterTo, float InnerFrom, float InnerTo);
                                              // 行 G11。角度（ラジアン、12 時から描画先で時計回り）と、From・To での外側と内側の半径（物理画素）

public enum ColumnAxis { Vertical, Horizontal }    // 行 G10。Horizontal: Left・Right を縦の範囲、上と下の縁を横の値として読む（x と y を入れ替えた台形）
                                              // 行 G4。左右の辺 x と、上と下の縁の左右の辺での y（物理画素）
```

- 座標は描画先の物理画素で、原点は左上、画素の中心は +0.5 にある。太さも物理画素で、DPI を掛けるのは呼び出し側である（GoG の層とホスト）。GPU は DPI を知らない
- **欠損**: 有限でない座標（NaN・±∞）の点の前後で折れ線を切る。その点に向かう線分と、そこから出る線分を描かない。破線の累計の長さは切れ目で 0 に戻す（要件 D-7）。M4 の結果は、`BreakBefore` の位置に NaN の点を置けばそのまま渡せる（§5.5.1）
- **引数**: `points` が 0 個か 1 個なら何も描かない（M4 の列の切れ目で 1 点が残る形は普通にあり、点として描かない方が意図に近い）。隣り合う同じ点（長さ 0 の線分）は描く（丸なら円。丸でない端と結合は下の「結合と端」）。`Width` は有限で 0 以上（0 は何も描かない）。`Dash` は、区間の数が 2 以上（`default(LineDash)` は 0 で外れる）、各区間が有限で 0 以上、`Period` が 0 より大きく、`Offset` が有限。`Join` と `Cap` は名前のある値。`Join` が `Miter` のとき、`MiterLimit` は有限で 1 以上（`default(LineStyle)` の `MiterLimit` は 0 で、丸の結合では見ない）。外れれば `ArgumentOutOfRangeException`。`LineDash.Of` は、区間が 0 個か、繰り返した後に 8 個を超えると `ArgumentOutOfRangeException`。`SetClip` の幅と高さは 0 以上（0 は何も描かない）で、矩形は描画先と重なる部分だけを使う
- **記録**: `DrawPolyline` は、Core の中で折れ線を線分のインスタンスに展開する（始点と終点、線分の始点までの破線の累計の長さ）。線分の記録は 2 成分で、深度の欄を持たない（2D のコマンドの深度はいつも「なし」、§5.1 の「3D への備え」）。バッファは使い回し、足りなければ 2 倍にする。温まった後のフレームの経路で確保しない（不変条件 3）。記録の配列は §8.5 の決まり 3 の初めての費用で、それまでより多くの記録を要るビューを初めて描くときだけ伸びる。`RenderList` は一度に 1 つのスレッドだけが使う。丸でない結合か端の折れ線は、部品の記録（結合と端、下）も同じ使い回しのバッファに展開する（行 R4）。部品は、run の内側の点ごとの結合と、run の両端の端で、線分の数 S と run の数 r に対して S + r 以下になる（segment・rule・errorbar のように 2 点の run が並ぶ折れ線では 2S、§5.5.3）。線分の中にある破線の区間の端は記録せず、シェーダが求める（区間の端がちょうど点に当たるときは、結合の代わりの端として記録する）（§5.3）。区間の数は線分の長さに比例するので、記録すると数が画素の数で抑えられない
- **結合と端（行 R4、Issue #128）**: `Join` と `Cap` の既定は丸で、破線が 2 区間以下なら行 R2 の形（線分ごとのカプセルの和集合）のまま描く。`Join` か `Cap` が丸でない折れ線と、破線が 3 区間以上の折れ線（R2 のシェーダはオンとオフの 1 組しか読まない）は、形を次の部品の和集合として描く（r は太さの半分）。
  - 線分: 線分に沿った長方形 [0, 長さ] × [−r, r]。両端で平らに切れる
  - 結合（折れ線の内側の点ごと）: 入る線分と出る線分の外側の角を埋める。`Bevel` は、結合の点と 2 本の長方形の外側の角の 3 点の三角形。`Miter` は、外側の 2 本の縁を延ばした交点までの四角形（結合の点・2 つの外側の角・交点）。`Round` は半径 r の円。結合の点から交点までの長さ / r = 1 / cos(θ / 2)（θ は 2 本の向きのなす角）が `MiterLimit` を超えれば `Bevel` にする（ちょうど上限ならマイターのまま）。SVG 1.1 §11.4 の `stroke-miterlimit` の miterLength / stroke-width = 1 / sin(φ / 2)（φ は 2 本の線分の間の角 = π − θ）と同じ比で、上限を超えたらマイターを面取りにするのも同じ。上限 1 未満は SVG でも誤り
  - 端（run の両端と破線の区間の両端）: `Butt` は何も足さない。`Square` は線分の向きに r だけ伸ばした長方形 [−r, 0] × [−r, r]。`Round` は半径 r の円
  - 向き: 長さ 0 の線分は、結合と端の向きを決めるときに飛ばし、長さのある隣の線分の向きを使う。2 本の向きがほぼ同じ（sin θ の絶対値が 1e-4 未満で、同じ向き）なら結合の部品を作らない（面積がほぼ 0 で、被覆は点の判定なので切れ目に筋が出ない、§5.3）。折り返し（逆向き）は、マイターの長さが限りなく大きいので `Bevel` になり、三角形の面積も 0 で、平らに切れた 2 つの長方形だけが残る（SVG 1.1 §11.4 の比の定義から出る形）。向きの決め方は SVG 2 §9.4（Path directionality）と同じで、長さ 0 の線分は最も近い長さのある線分の向きを使う
  - 長さ 0 の線分だけの run（同じ点の並び）は、`Round` なら円、`Square` なら一辺 2r の正方形、`Butt` なら何も描かない（SVG 2 §13.5.4 の長さ 0 の部分パス）。正方形は正の x 軸にそろえる（SVG 2 §9.4 で、パス全体の長さが 0 なら向きは正の x 軸）。Canvas 2D は長さ 0 の部分パスを捨てて描かない（HTML の「trace a path」の手順 2・3）ので、Canvas とは違う
  - NaN の切れ目では結合を作らず、切れ目の両側の run の端に `Cap` を付ける
  - 部品の和集合は、画素の中の 32 点の覆いで作る（§5.3）。部品どうしが辺で接するだけでも、和集合に切れ目の筋が出ない
- **文字列（行 T1）**: `DrawText` は、文字列の参照・位置・スタイルを記録するだけで、整形しない（整形はバックエンドが描くとき、§5.6）。記録は使い回すバッファに書き、温まった後は確保しない。命令は記録の順に描き、折れ線と文字列が混ざっても後の命令が上に乗る。`text` が null なら `ArgumentNullException`、空なら何も描かない。`position` が有限でなければ `ArgumentOutOfRangeException`。`Size` が有限で 0 より大きく 512 以下でなければ、または太さ・揃え・回転が名前のある値でなければ `ArgumentOutOfRangeException`。`FontFamily` か `Locale` が null なら `ArgumentNullException`、空なら `ArgumentException`。切り抜きは折れ線と同じく、記録したときの `SetClip` が文字列にも当たる
- **span の文字列（行 I1c、Issue #266）**: `DrawText(ReadOnlySpan<char>, …)` は、文字をリストが持つ文字の置き場（`char` の配列。足りなければ 2 倍にして、縮めない。`Clear` で空に戻す）に写し、記録は置き場の中の始まりと長さを持つ。文字列の `DrawText` も同じ置き場に写す（記録の形を 1 つにする）。温まった後は、どちらも確保しない。引数の検査は文字列の `DrawText` と同じ（null の代わりに空の span は何も描かない）
- **矩形（行 G3、Issue #111）**: `DrawRect` は、左上 (x, y)、幅と高さの軸に沿った矩形を `color` で塗る。各画素に、矩形と画素の正方形が重なる面積をカバレッジとして与える。画素 (i, j) のカバレッジは ox · oy で、ox = clamp(min(i + 1, x + width) − max(i, x), 0, 1)、oy も同じ（軸に沿った矩形の重なりは、x と y の重なりの長さの積で正確に決まる）。整数の端の矩形はカバレッジがちょうど 1 か 0 で、端数の端は面積の分だけ薄くなる（G4 の棒もこの命令で描ける）。前乗算した色にカバレッジを掛けて、`ONE`・`INV_SRC_ALPHA` で合成する。重なる矩形はそれぞれが合成される（折れ線の MAX のように 1 つの形にはしない。棒もパネルも重ならない）。`x`・`y` が有限でない、`width`・`height` が有限で 0 以上でなければ `ArgumentOutOfRangeException`。幅か高さが 0 なら何も描かない。切り抜きは折れ線と同じく記録したときの `SetClip`。記録は 2 成分で、深度の欄を持たない（深度はいつも「なし」、§5.1 の「3D への備え」）。バッファは使い回し、温まった後は確保しない。枠線は行 G4 の rect の Geom で描く
- **列の台形（行 G4、Issue #120）**: `DrawColumns` は、台形ごとに、x が [Left, Right]、y が上の縁と下の縁の間（それぞれ左右の辺の値を結ぶ直線）の領域を `color` で塗る。カバレッジは、画素の正方形と領域が重なる面積で、矩形（上）と同じく正確に求める。画素 (i, j) では、x ∈ [max(i, Left), min(i + 1, Right)] で、|clamp(下の縁(x), j, j + 1) − clamp(上の縁(x), j, j + 1)| を積分した値である。2 つの縁の間の面積で、上と下の順によらない（縁が交わる列は蝶ネクタイの形に塗る）。縁が直線なので、clamp の折れ目と縁の交点で区切れば閉じた式になる（PR #121 のレビュー）。台形どうしは重ならない前提で（area と band は画素列ごとに 1 つ）、それぞれが合成される。座標が有限でない台形、または Left ≥ Right の台形は描かない（例外にしない。写した値が有限でない所は §4.2 のとおり落とすため）。切り抜き・記録・確保は `DrawRect` と同じ。1 回の呼び出しの台形は 1 つの命令で、同じ切り抜きの続く命令はまとめて描く
- **台形の向き（行 G10、Issue #136）**: `ColumnAxis.Horizontal` の台形は、`Left`・`Right` を縦の範囲（上から下）、`TopLeft`・`BottomLeft` を `Left` の行での横の両端、`TopRight`・`BottomRight` を `Right` の行での横の両端として読む。被覆は `Vertical` の定義の x と y を入れ替えたもの（画素の正方形と領域が重なる面積）で、シェーダは同じ式に入れ替えた座標を渡す。flip した area と band が使う（§4.4）。`axis` は名前のある値で、外れれば `ArgumentOutOfRangeException`（PR #142 のレビュー）
- **極座標の台形（行 G11、Issue #145）**: `DrawSectors` は、台形ごとに、角度 θ が [From, To]、半径 r が内側の縁と外側の縁の間（それぞれ From と To での値を θ に沿って線形に結んだもの）の領域を、`center` のまわりに `color` で塗る。θ は 12 時から描画先で時計回りに測る（点は center + r · (sin θ, −cos θ)）。被覆は、画素の中の 32 点（R4 の `LineMask` と同じ n-rooks の並び、§5.3）を (θ, r) へ逆に写し、内側に入る点の数 / 32 とする。θ は From の周りの 1 周の中へ折り返して比べるので、12 時をまたぐ台形（From < 0 や To > 2π）も描ける。内と外の縁が入れ替わった所は、2 つの縁の間（順によらない）を塗る。座標が有限でないもの、From ≥ To のもの、To − From > 2π のものは描かない（例外にしない）。`center` が有限でなければ何も描かない。記録では、台形を幅 π / 16 以下の小片に等分し（縁の半径は切れ目で線形に取る）、小片ごとにその辺の向き (sin θ, −cos θ) を倍精度で求めて持つ（§5.3）。切り抜き・記録・確保は `DrawRect` と同じ。1 回の呼び出しの台形は 1 つの形として 1 回だけ塗る: 画素の被覆は、32 点のうちどれかの台形に入る点の数 / 32 である。極座標の台形の境（放射線と弧）は描画先の画素の境に乗らないので、台形ごとに合成すると、境の画素が 2 つの台形に被覆 a と b（a + b = 1）で分かれ、合成後のアルファが 1 − ab になって筋が出る（`DrawColumns` の台形の境は整数の画素列にあるので出ない）。1 回の呼び出しは 1 つの命令で、続く命令はまとめない（別の呼び出しは別の形として重ねて塗る）。真の面積との差の上限は、放射線の辺（直線）で `LineMask` の 32 点の並びを測った 0.111、円弧の縁で 0.112（§5.3）
- **破線**: `LineDash` は、最大 8 区間（オンとオフを交互に。偶数番がオン）と開始のずれを持つ。オン・オフ 1 組の形は行 R2 から（XylemUI と同じ形、`src/XylemUI.Rendering.D3D11/QuadShaders.cs`）。区間を並べる `LineDash.Of` は、SVG の `stroke-dasharray` と同じく奇数個を 2 回繰り返す（行 R4）。8 区間はインラインに持ち、確保しない。`LineStyle` は値で比べるので、§4.8 の差分は区間の変更を見落とさない。折れ線に沿った長さの累計を CPU が線分ごとに求めるので、破線は結合をまたいで続き、NaN の切れ目で 0 に戻る。
  - 意味は SVG 2 §13.5.7（Computing the shape of the stroke）と同じ（行 R4）: 線をオンの区間で切り、各区間の両端に `Cap` を付け、区間の内側にある結合だけに `Join` を付ける。奇数個の繰り返しは SVG 1.1 §11.4 の `stroke-dasharray` と、Canvas の `setLineDash` の手順 2 と同じ。結合の点の累計の長さがオンの区間の内側（端ちょうどは除く）にあるときだけ結合の部品を作る。区間がちょうど結合の点で終わるときは、そこが端になる
  - 長さ 0 のオンの区間（`On` 0 の点の列）は、`Round` なら円、`Square` なら線分の向きにそろった一辺 2r の正方形を描き、`Butt` なら描かない（SVG 2 §13.5.7 の、始まりと終わりが同じ位置の区間に 2 つの端を付ける形。XylemUI の `QuadShaders.cs` 276 行目の `DashDrawn` も、長さ 0 の区間を平らな端でだけ描かない）
  - 丸の結合と丸の端の 2 区間の破線（既定）は、行 R2 のとおり各区間がカプセルになる。3 区間以上なら、丸でも部品の和集合で描き、結合は円、端は円になる

**マーカー（行 R3a、Issue #431）**: 公開の `RenderList` に、点の印を描く命令を足す。座標と大きさは、ほかの命令と同じ物理画素である。

```csharp
namespace HyperPlot.Rendering;                // Core

public readonly record struct MarkerStyle(Color Color, float Size, MarkerShape Shape = MarkerShape.Circle, float Stroke = 1);   // Size は直径、Stroke は十字と斜めの十字（行 R3f）の線の太さ。物理画素

public sealed class RenderList
{
    public void DrawMarkers(ReadOnlySpan<Vector2> centers, in MarkerStyle style);                              // 同じ見た目の点
    public void DrawMarkers(ReadOnlySpan<Vector2> centers, ReadOnlySpan<Color> colors, in MarkerStyle style);  // 点ごとの色（style.Color は使わない）
    public void DrawMarkers(ReadOnlySpan<Vector2> centers, ReadOnlySpan<Color> colors, ReadOnlySpan<float> sizes, ReadOnlySpan<MarkerShape> shapes, in MarkerStyle style);
                                                        // 行 R3f。点ごとの色・直径・形。空の並びは style の値を全部の点に使う
}
```

- **記録**: 点 1 つが 32 バイトの `MarkerInstance`（中心 8、直径 4、形と十字の太さ 4、乗算済みの色 16）で、rect の記録と同じ大きさである。形は下の 8 ビット、十字の太さはその上に 16 分の 1 画素の単位で入れる。大きさと形も点ごとに持つので、行 R3f の点ごとの大きさと形は、記録の形を変えずに足せる。命令は、点ごとではなく `DrawMarkers` の呼び出しごとに 1 つで、点の並びの範囲と切り抜きを持つ（`MarkerCall`。131,072 点の層で、命令と切り抜きを点の数だけ持たないため）。続く呼び出しは、切り抜きが同じなら 1 回の `DrawInstanced` にまとまる
- **引数**: 中心が有限でない点は描かない（欠損）。`Size` は 0 より大きい有限の値、`Stroke` は 0 より大きく 4,096 以下、`Shape` は名前のある値でなければ `ArgumentOutOfRangeException`。`colors` の長さが `centers` と違えば `ArgumentException`。行 R3f の形は、`colors`・`sizes`・`shapes` のそれぞれが、空か `centers` と同じ長さでなければ `ArgumentException`。`sizes` の値が 0 より大きい有限の値でない点は描かない（中心が有限でない点と同じ欠損）。`shapes` に名前のない値があれば `ArgumentOutOfRangeException`。どの例外も、点を記録する前に投げる（`shapes` は先に全部を確かめる）。例外のときは何も記録しない（今の 2 つの口と同じ約束）
- **形**: 円は中心からの距離、正方形は rect と同じ面積の重なり、十字は 2 本の帯（太さは `Stroke`。層の点は max(1, round(s)) 物理画素を渡す。注釈と同じ）で、2 本の面積の和から重なりの正方形を引いて、画素の被覆を求める。円は `saturate(半径 + 0.5 − 距離)` で、標本を取らない。注釈とホバーの印（今は扇形と矩形と折れ線）は、この行では変えない。行 R3f で、注釈のマーカーを `DrawMarkers` に移す（下の「行 R3f の形」）。ホバーの印は変えない
- **行 R3f の形**（Issue #448）: 三角形・ひし形・斜めの十字を足す。どれも、正方形と同じく、中心を中心とする 1 辺が直径の箱に収まる
  - 三角形: 上向きで、頂点は箱の上の辺の中央、底辺は箱の下の辺の全部
  - ひし形: 頂点は箱の 4 辺の中央
  - 斜めの十字（`X`）: 箱の対角線 2 本に沿う帯。太さは十字と同じ `Stroke` で、帯の端は箱で切る
  - 被覆: 三角形とひし形は、辺ごとの符号つき距離の最大 d から `saturate(0.5 − d)`（円と同じく縁が 1 画素の幅。標本を取らない）。d には箱の 4 辺までの距離（max(|x|, |y|) − 半径）も入れる。斜めの辺だけでは、とがった頂点の先に被覆が 1 画素あまり漏れ、印の四角（箱を 0.5 画素広げて画素に丸めた範囲）で切れたり切れなかったりするからである（行 R3f の実装、Issue #454。三角形の頂点の上の画素で、参照と 12/255 ずれて見つかった）。斜めの十字は、対角線からの距離と太さの半分から帯ごとに同じ式で求め、2 本の大きい方を取り、箱の被覆を掛ける
  - 被覆と面積: 被覆の式は、画素の中心で求める近似で、和は形の面積と一致しない。円の式を面積で足すと π(r² + 1/12) で、円の面積より π/12 画素² 大きい（直径 4 画素で 2.1 %、PR #449 のレビュー）。画素の中心で標本を取る分も加わる。式を画素の中心で求めた和と面積の差の最大（太さ 1 画素、中心の端数を 40 通り。設計のための数値の計算で、シェーダの計測ではない）:

    | 形 | 直径 4 | 直径 9 | 直径 24 |
    | --- | --- | --- | --- |
    | 円 | 0.54 画素²（4.3 %） | 0.64（1.0 %） | 0.88（0.2 %） |
    | 正方形 | 0.01 | 0.05 | 0.14 |
    | 十字 | 0.01 | 0.05 | 0.03 |
    | 三角形 | 0.94（11.7 %） | 0.77（1.9 %） | 1.50（0.5 %） |
    | ひし形 | 0.92（11.6 %） | 0.48（1.2 %） | 0.99（0.3 %） |
    | 斜めの十字 | 1.63（17.5 %） | 2.30（9.8 %） | 6.63（10.0 %） |

    斜めの十字の差が大きいのは、太さ 1 画素の斜めの帯の被覆（幅 2 画素の山形）を、対角線に沿って 1/√2 画素おきの画素の中心で取るためで、和が中心の端数によって約 ±10 % 動く。縁の幅を、辺の法線に写した画素の幅（45 度で √2）に広げた式も計算した: 斜めの十字は直径 24 で 5.8 % に減り、三角形とひし形の直径 4 は 14.3 % と 12.3 % に増えた（この比べは、箱の辺を入れる前の式での値）。どちらも決め手がないので、式の単純な方（縁の幅 1 画素）を取る。行 R3f の実装のゴールデン画像（§10.1 の (45)、640 × 360）では、並んだ 3 つの斜めの十字の明るさの違いは、目で見て分からなかった
  - 形の番号は `MarkerInstance` の下の 8 ビットに入るので、記録の大きさ（32 バイト）は変わらない。常駐の点（`ResidentMarkerRun`）も同じ 6 つを描く
  - 注釈のマーカー（§6.5）は、中心 1 つの `DrawMarkers` で描く（直径は半径の 2 倍、`Stroke` は max(1, round(s))）。形の描き方を 1 か所にするためである。今の 3 つの形は、扇形・矩形・折れ線から替わるので縁の画素が変わりうる。注釈のマーカーを含むゴールデン画像は今はないので、作り直す基準はなく、6 つの形の場面を足す（§10.1 の (49)）。ヒットテストの形は円のまま（§6.3）
- **常駐の点**（internal）: `DrawResidentMarkers(in ResidentMarkerRun run)` は、`ResidencyCache` のページ（下の「常駐キャッシュ」）の点の全部を、1 つの見た目で描く。記録は、ページの番号、ページの点の数、セルの表、x と y の入れ替え、画素を留める範囲、直径・形・色、切り抜きである（§5.5.2 の「GPU での写し方と精度」）。行 R3b2 から、記録はページの中の最初の点と点の数を持ち、ページの続いたブロックの範囲を描く（§5.5.2 の「行 R3b2 の重なりと予算」）。最初の点と点の数は負でなく、その和はページの 65,536 点を超えない（超える記録は `ArgumentOutOfRangeException`）。まだ GPU にないページの記録は、スロットを −1 にして入れ、何も描かない（Issue #528）。密度の面とラスタのタイルの画像の記録も同じである（§8.5 の決まり 2、Issue #711）。行 R3d2 から、エンコードを持つ層の記録は、エンコードのページと、点ごとの値の読み方（色の表の行、パレットの表、大きさの写像）も持ち、直径・形・色は点ごとにエンコードから引く（行 R3d3 から色と形の番号も）。常駐のデータを指す命令なので、画像の `DrawImage` と同じく公開しない

### 5.2 GPU の抽象

バックエンドが実装する契約 `IGpuBackend` は、汎用の GPU API ではなく、決まった数のパイプラインの集合である。

- 資源: バッファ・テクスチャの生成・部分更新・破棄、描画先（層のテクスチャ）、readback
- パイプライン: 線分・点・矩形・密度タイル・画像・グリフ（行 T1、§5.6）・層の合成。compute は v1 では密度の集計（§5.5.2 の中間の領域、計測で必要になった場合）だけ
- フレーム: 開始・終了・GPU 時間の計測（タイムスタンプのクエリ）
- 層（行 I2b、Issue #347 の決定 1）: 描画先と同じ大きさの層のテクスチャへ描く口と、そのテクスチャを描画先へ写す口（§5.4）。行 I2b の実装（Issue #351）で次の形にした
  - **描く口**: 層のテクスチャは、`CreateRenderTarget` で作るふつうの描画先である。描くのは今の `Draw` で、新しい口は足さない
  - **写す口**: `void Copy(IRenderTarget source, IRenderTarget destination)` は、同じ大きさの描画先の画素をすべて写す（D3D11 は `CopyResource`）。開いたフレームがなければ自分のフレームで行い、確保しない。null は `ArgumentNullException`、ほかのバックエンドの描画先、同じ描画先どうし、大きさの違う 2 つは `ArgumentException`
  - **デバイスの番号**: `long DeviceGeneration` は、喪失の後にデバイスを作り直すたびに 1 増える。作り直すと描画先の画素は消える（透明になる）ので、エンジンは残した層を、番号が動いたフレームで描き直す。番号はほかのことでは動かない

3D（§13）は、メッシュ（陰影）、ボリューム（レイマーチ）、半透明の合成のパイプラインを足す。3D の行（K1〜K7）の前に備えるのは契約の形だけである。深度のモードは 3 成分のコマンドだけが持ち、2D のコマンドの記録は深度の欄を持たない（§5.1 の「3D への備え」）。`IGpuBackend` の資源の種類は描画先に深度のテクスチャを付けられる形にする。3 成分のコマンドと、線分と点の 3 成分のパイプライン、`DepthFormat.Float32` の描画先（深度のテクスチャ）は、行 K1b で足した（§5.3 の「深度」と「3 成分のコマンド」）。深度のない描画先に、深度のモードが `None` でない 3 成分のコマンドを `Draw` したら、何も描かずに `ArgumentException` にする（§13.2 の「行 K1」、Issue #509 の決定 3）。2D のシェーダは 2 成分・深度なしのままである。v1 で描かない経路のコードとテストと GPU 時間の計測を v1 に持たせないためで、シェーダのコードは通らない画素も含めて描く画素すべてを遅くする（`.cursor/rules/perf.mdc`）。

パイプラインを固定にしたのは、Metal と wgpu のバックエンドを、それぞれ 10 程度のシェーダとその呼び出しだけで足せるようにするためである（要件 N-6）。契約は `HyperPlot.Rendering` 名前空間の公開の型で、利用者向けの API とは文書を分ける。

契約は、作った行が実装してテストした分だけを公開する。行 R1 は、デバイス・オフスクリーンの描画先・塗りつぶし・readback・フレームの開始と終了を持つ。行 R2 は `RenderList` の折れ線を描く `Draw` を足す（§5.1）。行 T1 は `Text`（`TextEngine`）と、`Draw` の文字列の命令を足す（§5.6）。行 G3 は `Draw` の矩形の命令を足す（§5.1）。行 G4 は列の台形の命令を足す。パイプラインはそれを作る行（線分は R2）で足し、GPU 時間の計測（タイムスタンプのクエリ）は最初に使う行 S2 で足す。まだない部分を `NotSupportedException` で先に公開しない（`.cursor/rules/scope.mdc`）。

```csharp
namespace HyperPlot;                          // Core

public readonly record struct Color(byte R, byte G, byte B, byte A);   // sRGB、8 ビット、前乗算しない

namespace HyperPlot.Rendering;                // Core

public enum DepthFormat { None = 0, Float32 = 1 }

public readonly record struct RenderTargetDescription(int Width, int Height, DepthFormat Depth = DepthFormat.None)
{
    public const int MaxSide = 16384;          // D3D11 のテクスチャの一辺の上限
}

public interface IGpuBackend : IDisposable
{
    bool IsWarp { get; }
    IRenderTarget CreateRenderTarget(in RenderTargetDescription description);
    FrameScope BeginFrame();                  // 喪失の後は、ここでデバイスと描画先を作り直す。行 S2 から FrameScope を返す
    void Draw(IRenderTarget target, RenderList list);   // 行 R2。フレームの外でも呼べる。別のバックエンドの描画先は ArgumentException、null は ArgumentNullException
    void EndFrame(long token);                // FrameScope.Dispose が呼ぶ。行 S2
    GpuFrameTime? LastFrameTime { get; }      // 行 S2。最近 GPU 時間の分かったフレーム、なければ null
    int FramesInFlight => 0;                  // 行 R3b4（Issue #677）。閉じたいちばん外のフレームのうち、GPU が終えたと分かっていない数。GPU を待たずに読む。既定の実装は 0 を返し、投げない（数えないバックエンドでは tick を飛ばさず、今と同じ。PR #684 のレビュー）。D3D11 は、数が 1 以上で喪失を読めば GpuDeviceLostException を投げうる（§5.2、行 R3b4）
    TextEngine Text { get; }                  // 行 T1。整形のキャッシュとアトラス（§5.6）
    ResidencyCache Images { get; }            // 行 G9。ラスタのタイルと色の表の常駐キャッシュ（下）
    FrameTick Tick { get; }                   // 行 R3b4。tick の物（§8.4）
}

// 行 R3b4: バックエンドごとに 1 つの tick の物（Issue #710）。Core が持ち、バックエンドが作る（ResidencyCache と同じ形）
public sealed class FrameTick
{
    public double GpuTimeScale { get; set; }            // 機械の速さの倍率、既定 1.0 = 参照機（§5.5.2 の「ほかの機械」）。正の有限の値でなければ ArgumentOutOfRangeException
}

// 行 G9: GPU に置くタイルの常駐キャッシュ（Issue #196）。Core が持ち、バックエンドは描くときに読む（TextEngine のアトラスと同じ形）
public sealed class ResidencyCache
{
    public const long DefaultBudget = 256L << 20;       // GPU のバイトの予算、256 MB
    public const int FrameUpload = 4 << 20;             // 1 フレームに送るバイトの予算、4 MB
}

public interface IRenderTarget : IDisposable
{
    RenderTargetDescription Description { get; }
    void Clear(Color color);
    void ReadPixels(Span<byte> destination);  // RGBA、前乗算を戻す、上の行から。Width · Height · 4 バイト
}

public readonly record struct GpuFrameTime(long Frame, TimeSpan Duration);   // 行 S2

public readonly struct FrameScope : IDisposable                              // 行 S2。確保なし
{
    public FrameScope(IGpuBackend backend, long token);   // バックエンドが BeginFrame で作る
    public void Dispose();                                 // backend.EndFrame(token)。default なら何もしない
}

public sealed class GpuDeviceLostException : Exception
{
    public int RemovedReason { get; }         // デバイスが返した理由の HRESULT
}

public sealed class HeadlessRenderer : IDisposable   // §7.5
{
    public HeadlessRenderer(IGpuBackend backend, int width, int height, PlotWorkerPool? pool = null, float scale = 1);   // pool は行 G1、scale は行 G3
    public int Width { get; }
    public int Height { get; }
    public float Scale { get; }            // 行 G3。DIP から物理画素への倍率（§4.6）
    public bool IsProvisional { get; }     // 行 R3b4、§5.5.2、§7.5。最後の Render の暫定の印
    public void Clear(Color color);
    public void Render(RenderList list);   // 行 R2
    public void Render(PlotSpec plot);     // 行 G1、§4.8
    public void Render(FigureSpec figure); // 行 G6c、§4.5
    public TextMetrics MeasureText(string text, in TextStyle style);   // 行 T1、§5.6、§7.5
    public void ReadPixels(Span<byte> destination);
    public void WritePng(Stream stream);
}
```

- `Color` は GoG（行 G7c の色のスケール）も使う型である。名前つきの色（`Colors`）とパレットは行 G7a で足す
- **常駐キャッシュ**（行 G9、Issue #196）: `ResidencyCache` は Core の型で、バックエンドごとに 1 つ（`IGpuBackend.Images`）。`TextEngine` のアトラスと同じく、Core が「どのタイルをどこに置くか」を決め、バックエンドは描くときに、書き換えた場所を送って描くだけである。公開するのは型と 2 つの定数だけで、中の口は internal（計画とバックエンドが使う）。作るのはバックエンドで、行 G9 で作れるのは Core の internal を読める D3D11 のバックエンド（`InternalsVisibleTo`）だけである。外の人が実装するバックエンドのための公開のコンストラクタと、送る場所を読む口は、外のバックエンドが出てから足す（PR #197 のレビュー）。予算（`DefaultBudget`）は行 G9 では固定で、使い手が変える口はない。1 つのキャッシュを複数の計画（WPF の同じ UI のスレッドのビュー、同じバックエンドの 2 つのレンダラー）が使うときのフレームと予算は、§5.5.2 の「キャッシュを分け合う計画」（行 R3b2、Issue #656）に、その tick は §8.4（行 R3b4）にある
  - **場所**: GPU のテクスチャの配列（面の並び）を、形式ごと（数のタイルは `R32_FLOAT`、RGBA は `R8G8B8A8_UNORM`）に持つ。面 1 つが「場所」で、258 × 258（タイルの 256 × 256 と 1 テクセルの縁、§5.3）、`R32_FLOAT` で約 260 KB である。配列は、64 面（約 17 MB）ずつ、予算（`DefaultBudget`、256 MB）まで足す。行 K4 の面のタイル（3D、§13.5）は、`R32_FLOAT` の 2 つめの配列に置く。面は 260 × 260（64² のタイルの 65 × 65 の頂点を 4 × 4 = 16 枚）で、ラスタと密度タイルの 258 × 258 の配列とは分ける。予算と 1 フレームの送り（下）は 2 つの配列で分け合う（Issue #489 の 2026-11-14 の決定 5）。配列は形式と面の形ごとに 1 つになる。色の表は、256 × 64 の `R8G8B8A8_UNORM` のテクスチャ 1 枚の行で、写像（`ColorMap`）ごとに 1 行（64 写像まで、行 G9 の実装。65 個めの写像で数のラスタを描くと、層の番号と上限を書いた `InvalidOperationException`。別の写像の色で黙って描かない、PR #201 のレビュー）
  - **記述子**: 場所ごとに「何を置いたか」（ミップマップの同一性・段・タイルの列と行・タイルの行の帯の印・数のタイルなら原点）を持つ。帯の印は、ミップマップがその段の 256 行の帯を書き直すたびに進む（§3.7。列の版で引くと、1 つのチャンクの書き換えで見えるタイルをすべて送り直すことになる。行 G9 の実装）。描く層は記述子で場所を引き、あればその場所を使う（LRU の順を前に出す）。なければ空いた場所か、最も古く使った場所（今のフレームで使っていないもの）を割り当て、Core がタイルの値（数のタイルは、値から原点を引いた `float`、RGBA は前乗算した値）を書き込み用の領域に書き、送る予定に入れる
  - **送る予算**: 1 フレームに送るのは `FrameUpload`（4 MB、`R32_FLOAT` のタイル 15 枚）まで。フレームはキャッシュのフレームで、行 R3b2 から（Issue #656）は tick である。行 R3b4 から、1 tick の送りの数はバックエンドの tick の物（§8.4）が持ち、tick を始めるときに 0 にする。同じキャッシュを使う全部の計画が、1 つの tick に合わせて `FrameUpload` までを送る。tick の印を渡さない使い手の tick がホストの tick とずれている間は、ホストの 1 tick の送りが `FrameUpload` を超えうる（§5.5.2 の「キャッシュを分け合う計画」の「tick のずれ」）。印を渡すホスト（WPF、§7.2）では超えない。予算を超えた分は次のフレームに回し、そのタイルの所は、置いてある粗い段のタイルで仮に描く（§5.5.3、不変条件 4 の暫定の表示）。仮の描画が残るあいだ、計画はホストへ描き直しを頼む（§8.2）。ヘッドレス（§7.5）は予算によらずすべて送ってから描く
  - **喪失**: バックエンドがデバイスを作り直すと、配列は空になり、キャッシュの記述子をすべて捨てる。次のフレームから、見えるタイルを Core の段（§3.7）から送り直す（不変条件 10、要件 N-9）。Core にタイルの写しは持たない（段とラスタが元である）
  - **確保**: 場所の表（形式ごとに 960 場所）と記述子の辞書、面の送りの並びは、キャッシュを作るときに上限の大きさで取り、伸ばさず、喪失の後も縮めない（§8.5 の決まり 1、Issue #711）。書き込み用の領域（`FrameUpload` の大きさ）も作るときに取り、窓のフレームでは伸びない。ヘッドレスの描画が `FrameUpload` を超える面を置くときの伸びは、§8.5 の決まり 3 の初めての費用である。フレームの道で確保しない（不変条件 3）
- **tick の物**（行 R3b4、Issue #710）: `FrameTick` は Core の型で、バックエンドごとに 1 つ（`IGpuBackend.Tick`）。tick の番号と印、キャッシュのフレーム、飛ばす決め、1 tick の送り、読みの場所、計画のフレームの始まりと終わり、機械の速さの倍率 `GpuTimeScale` を持つ（§8.4）。作るのはバックエンドで、`ResidencyCache` と同じく、行 R3b4 で作れるのは Core の internal を読める D3D11 のバックエンドと試験のバックエンドだけである。公開するのは型と `GpuTimeScale` だけで、ほかの口は internal。行 R3b5 で足す GPU のクロックを追う比（§5.5.2 の「クロックを追う比」）も internal の状態である
- `RenderTargetDescription` の幅と高さは 1 以上 16,384 以下（D3D11 のテクスチャの一辺の上限）で、外れれば `ArgumentOutOfRangeException`。`Depth` が `DepthFormat` の名前のある値でなければ、これも `ArgumentOutOfRangeException`
- **フレームと GPU 時間（行 S2）**: `BeginFrame` は `FrameScope` を返し、その `Dispose` がフレームを閉じる（`using var frame = backend.BeginFrame();`）。例外で抜けるときも `using` が閉じるので、呼び出し側が `try` / `finally` を書く必要はない。フレームは入れ子にできる。いちばん外の `BeginFrame` がフレームを開いて番号（0 から 1 ずつ増える）を振り、それを閉じたときにフレームが終わる。`CreateRenderTarget`・`Clear`・`ReadPixels`・`Draw` は中で `BeginFrame` を開いて `using` で閉じるので、外のフレームが開いていればその一部になり、開いていなければそれだけで 1 つのフレームになる（例外で抜けるときも閉じる）。`BeginFrame` は開くたびに新しいトークンを振り、`EndFrame(token)` は、そのトークンが開いているフレームなら、それとその中でまだ開いているフレームを閉じ、閉じたものや `default` のトークンなら何もしない。`EndFrame` は公開の契約だが、呼ぶのは `FrameScope` で、対応がなくても例外を投げない（`csharp.mdc`: 段階の違いで投げない。オーナーの判断、PR #59 のレビュー）。GPU 時間は、いちばん外のフレームの開始（行 R3b4 の Issue #677 の実装からは、そのフレームで最初に命令を送る口を呼んだところ。下の「終わっていないフレーム」）から終わりまでを、タイムスタンプのクエリで測る。結果は数フレーム後にしか読めないので、`LastFrameTime` は、GPU 時間の分かった最も新しいフレームの番号と時間を返す。まだ分かったフレームがなければ null。読むのは閉じるときと `FramesInFlight` を読むとき（下の「終わっていないフレーム」）で、待たずに読める分だけ読む（同じフレームの中で待つと、GPU がフレームの間に空になってクロックを下げる。`docs/benchmarks/r2-lines.md`）。GPU の時計が乱れた（disjoint）フレームは飛ばす。喪失を見たフレームは、その後に中で作り直されても時間を持たない（喪失でクエリを捨て、作り直したクエリには測りかけのフレームがない。印は持たない）。喪失の状態でフレームを閉じるのは、入れ子を戻すだけである（§5.3）
- **終わっていないフレーム（行 R3b4、Issue #677 の 2026-11-29 の決定）**: `FramesInFlight` は、閉じたいちばん外のフレームのうち、GPU がまだ終えたと分かっていないものの数を、GPU を待たずに返す。読むたびに、終わったかを今わかる分だけ確かめる（D3D11 は §5.3 の「GPU の先行」）。tick の印を渡した `PlotEngine.RenderFrame` のうち、tick に最初に入ったものがこれを読み、2 以上なら、その tick を描かずに飛ばす（§7.1 の「tick を飛ばす」、§8.4 の「飛ばすもの」。まだフレームを描いていないエンジンは飛ばさない）。数を数えた後、1 以上なら、デバイスの喪失を読み（D3D11 は `GetDeviceRemovedReason` を 1 回）、取り除かれていれば、ほかの呼び出しと同じく喪失の状態に移って `GpuDeviceLostException` を投げる。tick を飛ばすエンジンはフレームを開かないので、喪失を知る所はこの読みしかない。読みが喪失を「まだ」と読むと、数が残ったまま飛ばし続ける（PR #705 のレビュー。PR #705（17eb152）が入れる。D3D11 の `D3D11Backend.FramesInFlight`）。tick の決めは数を読み終えてから置くので、読みが投げても決めは置かれず、次に入るエンジンが読み直す。そのときデバイスは喪失の状態で数は 0 なので描き、`BeginFrame` がデバイスを作り直す（§8.4 の「飛ばすもの」）。GPU の列は 1 つなので、そのバックエンドのいちばん外のフレームは、エンジンのものもヘッドレスの `Render` のものも、どれも数に入る。命令を送る口（`CreateRenderTarget`・`Clear`・`ReadPixels`・`Draw`・`Copy`、D3D11 の写しの型の作成と `Present`）を 1 つも呼ばずに閉じたいちばん外のフレームは、閉じるときに何も送らず、GPU 時間を持たず、`FramesInFlight` に数えない。番号は振る。WPF のビューが tick を飛ばしたときの外のフレームがこの形になる（§7.2）。喪失の状態（投げた後）と破棄の後は 0 を返す（`LastFrameTime` と同じく、組を捨てたため）。確保しない（不変条件 3）
- `Clear` と `ReadPixels` はフレームの外でも呼べる。バックエンドがその中でフレームを開いて閉じる（上の「フレームと GPU 時間」）。`Clear` は、各色を前乗算した整数 `k = (c · a + 127) / 255`（整数の除算）を CPU で求め、`k / 255f` を描画先に書く。GPU の float から UNORM への変換は最も近い整数に丸め、`k / 255f · 255` の誤差は 1e-5 程度なので、書かれる値はちょうど `k` になる
- `ReadPixels` は `destination` が `Width · Height · 4` バイトより短ければ `ArgumentException`。前乗算を戻す式は、各色について `(k · 255 + a / 2) / a`（整数の除算で、ちょうど半分は切り上げ。`a` が 0 なら 4 つとも 0）である。前乗算の式は半分にならない（`2ca = 255(2m + 1)` は左が偶数で右が奇数）が、戻しの式は `a` が偶数のとき半分になりうる（例: `Color(43, 43, 43, 6)` は `k = 1`、`1 · 255 / 6 = 42.5` で 43）ので、丸めを整数の式で決める

### 5.3 D3D11

- TerraFX.Interop.Windows の宣言で D3D11 / DXGI の COM の vtable を直接呼ぶ。`D3D11CreateDevice` は `D3D11_CREATE_DEVICE_BGRA_SUPPORT` を付け、機能レベル 11_1 と 11_0 を求める。ハードウェアのデバイスが作れなければ WARP に落とす（要件 §3）
- デバイスは図ごとではなくプロセスに 1 つ持ち、複数のビューで共有する。`D3D11Backend.Shared` は初めて読まれたときにデバイスを作り、プロセスの終わりまで使う（`Dispose` は何もしない）。テストや別のデバイスが要るときは `D3D11Backend.Create(bool useWarp = false)` で自分のバックエンドを作り、`Dispose` でデバイスとまだ破棄されていない描画先を解放する。解放の後の描画先は `ObjectDisposedException` を投げる。デバイスが作れなければ（WARP も含めて）、`Shared` の読み出しと `Create` が `InvalidOperationException`（`HResult` つき）を投げる
```csharp
namespace HyperPlot.Rendering.D3D11;

public sealed class D3D11Backend : IGpuBackend
{
    public static D3D11Backend Shared { get; }                  // プロセスの終わりまで。Dispose は何もしない
    public static D3D11Backend Create(bool useWarp = false);    // 自分のバックエンド。Dispose で解放する
    public bool IsWarp { get; }
    // IGpuBackend の残り（CreateRenderTarget・BeginFrame・EndFrame・Dispose）
}
```

- 即時コンテキストは一度に 1 つのスレッドだけが使う（v1 は描画のスレッド、§8.1）。バックエンドはスレッドを検査せず、XML ドキュメントに書く
- D3D11 の描画先の `ReadPixels` は、読み出し用（staging）のテクスチャを描画先ごとに 1 つ作って使い回し、2 回目からは確保しない。`CopyResource` の後の `Map`（`D3D11_MAP_READ`）が GPU の完了を待つのは、不変条件 7 の「ヘッドレス描画の readback を明示的に求めた場合」である。行の幅は `RowPitch` で読み、上の行から書く
- XylemUI はウィンドウごとにデバイスを持ち（`src/XylemUI.Rendering.D3D11/D3D11Renderer.cs` 78〜80 行目）、最初の `D3D11CreateDevice` は 160〜175 ms かかった（XylemUI の `docs/design.ja.md` 3066 行目）。図ごとに作ると、この時間とメモリを図の数だけ払う
- **描画先**: `B8G8R8A8_UNORM`、前乗算アルファ、MSAA なし。`_SRGB` のビューは使わず、sRGB の値をそのまま持ってそのまま合成する（WPF の `D3DImage` と同じ）。アンチエイリアスはシェーダで行う（行 R2）。描画先は、ホストが渡す共有テクスチャ（WPF）か、バックエンドが作るオフスクリーンのテクスチャ（ヘッドレス）である。スワップチェーンは v1 では持たない（後の XylemUI のホストで要るかを決める）
- **深度（行 K1、Issue #509 の決定 3）**: `DepthFormat.Float32` の描画先は、同じ大きさの 32 ビット浮動小数点の深度のテクスチャと深度のビュー（`DXGI_FORMAT_D32_FLOAT`）を持ち、`Clear` が深度を 1 にする。テクスチャの形式は `DXGI_FORMAT_R32_TYPELESS` で、シェーダが読むビュー（`DXGI_FORMAT_R32_FLOAT`）も作る。丸でない線の被覆のパスが、深度をシェーダで読んで検査するためである（下の「3 成分のコマンド」）。深度のテクスチャは、深度を検査する 3 成分のコマンドを初めて描くときに作り、1 で消す。3D のない図の描画先は、`Float32` を求めても深度のメモリ（1,920 × 1,080 で 8,294,400 B）を持たない。デバイスの喪失の後も、同じく次に要るときに作り直す（Issue #843 の決定 2）。`HeadlessRenderer` の描画先は `Float32` を求める。描画先の `Copy` は色だけを写し、深度は写さない（層の写しの深度は行 K2 で決める）。共有テクスチャ（WPF、§7.2）の描画先も、深度のテクスチャはバックエンドが作って持つ。3 成分のコマンドは `DepthMode` ごとの深度の状態（`None` は検査も書き込みもなし、`Test` は検査だけ、`TestWrite` は検査と書き込み）で描く。2D のコマンドは、深度を検査も書き込みもしない状態で描く（D3D11 の既定の深度の状態は検査ありなので、明示して置く）。深度のテクスチャがあっても、2D の画素は変わらない。線と印の深度の書き方は、試作（Issue #513）で決めた（ADR 0004）
  - **線（`DrawPolyline3D`）**: 折れ線ごとに、2D の 3 パス（下の「折れ線の描き方」）に深度のパスを 1 つ足す（試作の `postpass`）。順は、(1) 被覆のパス（線分の四角、ピクセルシェーダが画素の中心で線分の最も近い点の深度を `SV_DepthGreaterEqual` で出し、`LESS_EQUAL` で検査して書かない。検査を通った断片だけが被覆を MAX で取る）、(2) 色のパス、(3) 0 に戻すパス（どちらも深度なし）、(4) 深度のパス（同じ線分の四角で、自分の画素の中心の被覆が 0.5 以上の所に深度を `LESS_EQUAL` で書く。色は書かない）。あとに描く折れ線とデータが、この深度で隠れる。`DepthMode.Test` は (4) を除いた 3 パス、`None` は 2D と同じ 3 パスである
  - **印（`DrawMarkers3D`）**: 1 回の呼び出しの印をすべて 2 回描く（試作の `half`）。1 回めは被覆が 0.5 以上の画素だけを混ぜて、深度を `LESS` で検査して書く。2 回めは被覆が 0.5 未満の縁だけを、検査だけで混ぜる。印は画面を向く円で、深度は中心の深度である。`DepthMode.Test` は 1 回で、検査だけで混ぜる
  - しきい値 0.5 は、試作で試した唯一の値である（ほかの値とは比べていない）
  - **費用**（Issue #513 の Result、ADR 0004）: 参照機（RTX 3060 Ti）、NativeAOT の Release、1,920 × 1,080、GPU を P0 に張りつけ、1e6 線分・幅 2 px の回転で、線の GPU 時間の p50 は、結び目（8 本）で深度なしの 0.91〜0.93 ms に対して 2.02〜2.05 ms（2.2 倍）、酔歩（16 本）で 1.32 ms に対して 3.94〜4.01 ms（3.0 倍）、p99 は最大 4.87 ms だった。差の内訳は、深度のパスが 0.75〜0.77 ms（結び目）と 0.81〜0.82 ms（酔歩）、被覆のパスの増えが 0.35 ms（0.81〜0.83 ms から 1.16〜1.18 ms）と 1.74〜1.80 ms（1.24 ms から 2.99〜3.04 ms）で、色と 0 のパス（0.07〜0.09 ms）は変わらない。印は 1e6 個・直径 4 px で p50 4.79〜5.00 ms・p99 5.48 ms（一様な点）、4.23〜4.29 ms・4.83 ms（結び目）だったが、GPU のクロックが回ごとに違う（750〜885 MHz）値で、ほかの方式との比はこの計測からは言えない。行 K1 の 131,072 行の場面の時間は、§9 の「3D の小さい道（行 K1）」で測る。被覆のパスの調整も、そこで見る（Issue #513 の決定 5）
- **3 成分のコマンド（行 K1b、Issue #843）**: `DrawPolyline3D` と `DrawMarkers3D` を、記録とパイプラインに分ける形である
  - **線は CPU が倍精度で投影する**（Issue #843 の決定 1。実線だけを GPU で投影する案は採らない）: `RenderList` が、点ごとに変換を倍精度で当て、近い面と遠い面で切り、画素の位置と深度を `float` で記録する（線分の記録 32 B: 両端の x・y・深度と、破線の位相）。破線の位相は投影した画素の長さで測り、結合と端は切った後の点に付き、2 つめと 3 つめのパスは線を囲む画素の矩形だけを描くので、どれも投影した点を CPU で要るためである。記録は 1 本の線の点の数に比例する。大きな線の層は行 K3 が別に作る
  - **印は GPU が投影する**: 記録は 24 B（位置、直径、形と太さ、色）で、呼び出しごとに、パネルの矩形まで掛けた 4×4 の `float` の行列を 1 つ持つ。形・大きさ・縁は 2D の印と同じ（§5.1）で、四角の向きはいつも画面である。線は倍精度、印は `float` で深度を求めるので、同じ点の線と印の深度は `float` の数刻み違いうる。印どうしも、深度の差が数刻みなら前後が入れ替わりうる（測った入れ替わりは、WARP の 1 画素の 6 刻みを除いて 3 刻み以内。丸めの幅は、倍精度の値から ±5 刻みまで。`docs/benchmarks/k1-3d.md`）。3 刻みは、既定のカメラで箱の幅の 7e-7 以下に当たる（遠い面の近くでの見積もり）ので、そのままにする（Issue #843 の決定 3）
  - **面での切り方**: 線分は、近い面と遠い面を横切る所で切り、片方の端が外にあっても残りを描く。切った端には線の端の形が付く。破線の模様は、描いた長さだけ進む（面の外の長さは数えない。Issue #843 の決定 4）。有限でない点は 2D と同じく線を切り、模様を始めからにする。印は、中心が面の外なら描かない
  - **面の上の点**（Issue #843 の決定 5）: 既定のカメラでは、箱の角 2 つが外接球に接する面のちょうど上に来る（§13.2）。丸めで外に出て消えないように、同次座標の z の式の各項の絶対値の和の 2^-20 倍までの外れは、面の上とみなす。深度は [0, 1 − 2^-24] に収める。印の 1 回めは `LESS` で検査し、消した深度は 1 なので、ちょうど 1 の深度の印は描けないためである。線の深度も同じ範囲に収める
  - **丸でない線**（折れた結合・角の端、行 R4 の描き方）: 被覆のパスは、32 点のマスクを UAV に書く。深度の検査は UAV への書き込みを取り消さないので、このパスは深度のテクスチャを SRV で読み、ピクセルシェーダの中で比べて、通らない断片を捨てる。結合と端の部品（32 B）は、その点の深度を持つ（端から見た線分の所では、下の決まりで選ぶ）。深度のパスは、部品ごとに、画素の中心が部品の内側にあり幅が 0.5 画素以上の所に書く
  - **端から見た線分**（画素の長さが 0）: 手前の端の深度を取る。丸でない線では、長さ 0 の線分は四角を持たず、結合と端の部品だけが見える。部品は、同じ画素の点に続けて重なる線の点のうち、最も手前の深度を持つ。始めの端・結合・終わりの端のどれでも、線をどちらの向きにたどっても同じである
  - **印の呼び出しはまとめない**: `half` の 2 回は、1 回の呼び出しの印の全部にかかる。続く呼び出しと 1 つの描画にまとめると、前後の重なりの縁の混ざり方が変わるので、2D の印と違ってまとめない
  - **パネルでは切り取らない**: 3 成分のコマンドも、切り取るのは `SetClip` の矩形だけである。箱の外の点の扱いは §13.2 の「行 K1」にある
  - **精度の測り方**: WARP で、CPU の 16 × 16 標本の z-buffer と比べる。線と印は上の試作の許容（§10 の表の K1 の行）に収まる。試作の場面のうち、面 z = 0 を先か後に描くものは、面を描くコマンドが行 K1b にないので試していない（行 K4 の面で足す）
- **折れ線の描き方（行 R2）**: 折れ線ごとに 3 回描く。
  1. **覆う割合**: 線分ごとに四角形を 1 つ描く（頂点は `SV_VertexID` から作り、インスタンスは線分の記録）。四角形は線分を太さの半分と 1 画素だけ広げたものである。ピクセルシェーダは画素の中心から線分（破線なら近い 2 本の破線）までの距離 `D` を求め、覆う割合 `saturate(0.5 + r − D) − saturate(0.5 − r − D)`（`r` は太さの半分）を、描画先と同じ大きさの R8 の中間テクスチャに `D3D11_BLEND_OP_MAX` で書く。この式は、幅 1 画素の箱の中で `[−r, r]` の帯が占める長さで、XylemUI の `saturate(0.5 − d) − saturate(0.5 − d − w)`（`QuadShaders.cs` 478 行目）と、`d` を辺までの距離 `D − r` と読めば同じ形である。1 画素より細い線は覆う面積の分だけ薄くなり、太さ 0 は何も描かない
  2. **色**: 折れ線の外接矩形に四角形を 1 つ描き、中間テクスチャの値を読んで、前乗算した色に掛けて描画先に `ONE`・`INV_SRC_ALPHA` で合成する
  3. **戻し**: 同じ四角形で中間テクスチャに 0 を書き、次の折れ線に備える

  2 と 3 の外接矩形は、有限の点の外接矩形を太さの半分と 1 画素だけ広げ、切り抜きと重ねたものである（NaN と ±∞ の点は入れない）。1 の四角形は端の丸と縁のアンチエイリアスの帯にも覆う割合を書くので、点だけの外接矩形では、その帯に色が乗らず、0 に戻らない値が中間テクスチャに残って次の折れ線の MAX に混ざる。2 で中間テクスチャをシェーダの資源として読む前に、描画先として束ねたビューを外す（D3D11 は同じテクスチャを描画先とシェーダの資源に同時に束ねられず、黙って外して警告を出す）。3 の前に、シェーダの資源の束ねも外す

  不透明の線も半透明の線も同じ経路で描く。線分を直接描くと、結合で隣の線分のカプセルが重なり、半透明の線は二重に濃くなり、不透明の線でも縁のアンチエイリアスの画素が二重に合成されて濃くなる。M4 の線は 1 画素列に 4 点あるので、結合はほぼ全画素にある。MAX で合成すると、折れ線は SVG と同じく 1 つの形として 1 回だけ塗られる（Issue #42、オーナーの判断）。中間テクスチャは描画先ごとに 1 枚（幅 × 高さ バイト）で、描画先と一緒に作り、喪失の後に作り直す
- **GPU 時間（行 S2）**: 128 組のクエリの輪（`D3D11_QUERY_TIMESTAMP_DISJOINT` 1 つと `D3D11_QUERY_TIMESTAMP` 2 つずつ。行 R3b4 の Issue #677 の実装から、イベントの問い合わせを 1 つ足す。下の「GPU の先行」の「数え方」）を持つ。組は、GPU がそのフレームを終えるまで読めない。GPU が詰まっている間、ドライバは CPU を GPU より何フレームも先に進ませるので、組の数はそのフレームの数より多くする（Issue #675、2026-11-28）。参照機では、2 つのエンジンが 1 tick に続けて描き、GPU が 1 tick に 16.7 ms を超えて働く場面で、組はそのフレームの最大 64 フレーム後に読めた。4 組の輪では 1,440 フレームのうち 137 フレームしか測れず、128 組では、輪が埋まって測らないフレームはなかった。行 R3b4 の Issue #677 の実装からは、tick の印を渡すエンジンは終わっていないフレームが 2 つ以上なら tick を飛ばす（下の「GPU の先行」、§8.4）ので、そのエンジンのフレームだけなら、読めていない組は多くて 1 ＋ 1 tick に閉じるフレームの数になる。128 組は、tick を飛ばさないフレーム（ヘッドレスの `Render` を続けて呼ぶ使い手、印を渡さない `RenderFrame` など）のために残す。いちばん外の `BeginFrame` で輪の次の組の disjoint を始めて開始の時刻を置き（Issue #677 の実装からは、そのフレームで最初に命令を送る口を呼んだときに置く。それより前に送るものはないので、測る時間は変わらない。下の「GPU の先行」の「何も送らないフレーム」）、`EndFrame` で終わりの時刻を置いて disjoint を終える。`EndFrame` は、古い組から順に `GetData`（`D3D11_ASYNC_GETDATA_DONOTFLUSH`）で読めるかを見て、読めた組から `LastFrameTime` を更新する。輪がすべて読めていない組で埋まっていたら、そのフレームは測らない（待たない）。いちばん外のフレームを閉じるときは、disjoint を終えた後に `ID3D11DeviceContext::Flush` を 1 回呼ぶ。`DONOTFLUSH` で読むだけでは、`Present` のないヘッドレスで命令が GPU に送られず、クエリがいつまでも終わらないことがある。`Flush` は送るだけで待たないと考えていたが、GPU が詰まると、ドライバは `Flush` の中で CPU を待たせる（Issue #677、下の「GPU の先行」）。時間は、2 つのタイムスタンプの差を `D3D11_QUERY_DATA_TIMESTAMP_DISJOINT` の `Frequency`（Hz）で割って秒にし、`TimeSpan` にする。クエリはデバイスと一緒に作り、喪失の後に作り直す
- **GPU の先行（行 R3b4、Issue #677 の 2026-11-29 の Result と決定）**: GPU が詰まると、ドライバは CPU を GPU よりおよそ 64 回の送り（`Flush`）の分まで先に進ませ、その先の `Flush` の中で CPU を待たせる。参照機（RTX 3060 Ti）で見た値で、ドライバの文書にある上限ではない。1 フレームに 1 回送るヘッドレスの道では 64 フレーム、1 フレームに 2 回送る WPF のホストと同じ形の道（`D3D11SharedSurface.Present` の `Flush` と、外のフレームを閉じるときの `Flush`）では 32 フレーム先まで進んだ。上限はフレームの数でなく送りの回数と見られる。ビューを置いてから、そのビューを描いたフレームが GPU で終わるまでの遅れは、p50 で、2 つのエンジン（σ 10 の塊を 2 つ）が 885〜901 ms、1 つのエンジン（σ 10 の塊の 1e7 点）が 1,192〜1,225 ms、WPF と同じ形の道（1e7 点）が 604〜634 ms だった。UI のスレッドは、`D3D11FrameTimer` を閉じるときの `Flush` の中で、tick ごとに 26.6〜27.2 ms（2 つのエンジン）と 17.8〜18.2 ms（1 つ）待ち、`Map`・`Clear`・描画の呼び出しは待たなかった。GPU が詰まらない場面（一様な 8e6 点、1 つのエンジン）では先行は 0 で、遅れは p50 10.0〜10.1 ms だった（Issue #677 の Result。NativeAOT の Release、1,920 × 1,080、6 DIP、不透明度 0.6 の `Points` の層、ビューを tick ごとに動かす。試作のブランチ `spike/677-gpu-lead` の b287609、タグ `r3b2-gpu-lead-spike`）。v1 はスワップチェーンを持たないので（上の「描画先」）、送りの先行を抑える `SetMaximumFrameLatency` は当てはまらない。そこで、表示のホストのエンジン（tick の印を渡した `RenderFrame`）は終わっていないフレームを数え、2 つ以上なら tick を描かずに飛ばす（§7.1 の「tick を飛ばす」、§8.4 の「飛ばすもの」。まだフレームを描いていないエンジンは飛ばさない。行 R3b4、Issue #710）。印を渡さない `RenderFrame` とヘッドレスの `Render` は飛ばさず、下の「残る待ち」のとおり `Flush` の中で待ちうる
  - **数え方**（数え方とその費用は §8.4 の「終わっていないフレームの数え方」。Issue #710 の 2026-12-05 の 3 回目の決定 2、Issue #704）: `FramesInFlight`（§5.2）は、上の GPU 時間の輪の組を使う。組は、disjoint と 2 つのタイムスタンプに、イベントの問い合わせ（`D3D11_QUERY_EVENT`）を 1 つ足した 4 つの問い合わせを持つ。いちばん外の `EndFrame` は、disjoint を終えた後にイベントを終え、それから `Flush` する。`FramesInFlight` は、`EndFrame` と同じく古い組から順に、4 つが `GetData`（`D3D11_ASYNC_GETDATA_DONOTFLUSH`。イベントは `BOOL` を読む）で読めるかを見て、読めた組を空け（GPU 時間もそこで `LastFrameTime` に入る）、残った組の数を返す。どの組のフレームも閉じるときに `Flush` したので、`DONOTFLUSH` で読んでも終わらないままにはならない。待たず、確保しない。`GetData` の答えは、`S_OK`（読めた）と `S_FALSE`（まだ）のほかを失敗とし、ほかの呼び出しと同じくバックエンドの確かめ（`Check`）に通す。喪失なら `GpuDeviceLostException` を投げる。喪失を返さずに「まだ」と答え続けるドライバもありうるので、`FramesInFlight` は、読んだ後に数が 1 以上なら、フレームを閉じるときと同じく `GetDeviceRemovedReason` でデバイスに尋ね、取り除かれていれば同じく投げる（PR #705（17eb152）が入れる。§5.2）。イベントが終わったことを、そのフレームまでの命令を GPU が終えたこととみなす（`D3D11_QUERY` の文書は、イベントが「GPU が命令の処理を終えたか」を判定すると書き、ほかの命令との順は書いていない。試作はこの読み方で測った）
  - **数えないフレーム**: 組を使わなかったフレーム（輪が埋まっていた）は数えない。輪が埋まっていれば数は 128 で、tick は飛ぶ。その間に閉じた組のないフレームは、古い組が読めて数が 2 を下回った後も GPU に残りうるので、そのぶん先行が増える（限界。エンジンの tick を飛ばす決めの下では、1 tick に 127 を超えるいちばん外のフレームを閉じたときだけ起きる）。問い合わせはデバイスと一緒に 128 組すべてを作り（`CreateQuery` も `Check` に通す）、1 つでも作れなければ、パイプラインを作れなかったときと同じく、デバイスを作れなかったものとして投げる（`InvalidOperationException`、喪失なら `GpuDeviceLostException`。バックエンドは喪失の状態のままで、次のフレームが作り直しを試す。下の「デバイスの喪失」）。機能レベル 11_0 は 4 種類の問い合わせを持つので、作れないのはデバイスの失敗である（2026-12-05 の持ち主の決定。PR #705（17eb152）が入れる。`D3D11FrameTimer` の `CreateQuery` を `Check` に通す）。欠けた組を残すと、輪の次の組がそこで止まり、それ以降のフレームを数えなかった（PR #705 のレビュー）。輪は全部あるかないかなので、組を始めるときに問い合わせがあるかを見ない。`FramesInFlight` を実装しない外のバックエンド（インターフェイスの既定の実装が 0 を返す）では、tick は飛ばず、今と同じに描く。喪失で組を捨てると数は 0 になる。作り直したデバイスには、終わっていないフレームがない
  - **何も送らないフレーム**: いちばん外のフレームの組は、そのフレームで最初に命令を送る口（`CreateRenderTarget`・`Clear`・`ReadPixels`・`Draw`・`Copy`、`D3D11SharedSurface` と `D3D11ReadbackSurface` の作成と `Present`）を呼んだときに始める。口を 1 つも呼ばずに閉じたフレームは、組を使わず、`Flush` もしない（§5.2）。喪失の後の `BeginFrame` がデバイスと描画先を作り直したときは、作り直した描画先を透明に塗る命令を送るので、口を呼んだときと同じく組を始め、閉じるときに `Flush` する（いちばん外のフレームの中で作り直したときは、そのフレームは喪失を見たので組を持たず、`Flush` だけする。Issue #686 の実装で決めた細部、2026-11-29）。WPF のビューが tick を飛ばすと、外のフレームはこの形になる（§7.2）。空のフレームを送ると、そのフレームは GPU の列の後ろで終わるまで数に入り、GPU が前のフレームを終えた後も次の tick を飛ばさせる。また `LastFrameTime` が 0 に近い時間を返す
  - **WPF の道の 2 回の送り**: 数えるのはいちばん外のフレームで、送りの回数ではない。WPF の道の 1 フレームは、送りが 2 回でも 1 と数える。2 つ未満に保つ決めの下で GPU に残る送りは、tick の初めに多くて 1 フレームの分（ヘッドレスのエンジンの道で 1 回、WPF の道で 2 回）と、その tick に描くフレームの分である
  - **残る待ち（限界）**: 1 tick の送りがドライバの上限に届くと、その tick の中の `Flush` はまだ待ちうる。参照機のおよそ 64 回では、1 tick に描くビューが、WPF で約 31 を超えるとき（2 + 2 × 31 = 64）と、ホストを介さないエンジンで約 63 を超えるとき（1 + 63 = 64）である。待つのは、上限を超えた送りを GPU が終えるまでである。AMD と Intel の GPU のドライバの先行は測っていない（Issue #677 の決定で実装の Issue #686 に回したが、測れる機械がなかった。§9 の「GPU の先行」）。上限の小さいドライバでは、この数も小さくなる。tick を飛ばさない使い手（tick の印を渡さない `RenderFrame`、ヘッドレスの `Render`）は、GPU が詰まると、上限の数によらず、いちばん外のフレームを閉じるときの `Flush` の中で待つ（行 R3b4 の Issue #677 の前と同じ。§8.4 の「飛ばすもの」）
- **丸でない結合と端（行 R4、Issue #128）**: `Join` か `Cap` が丸でない折れ線と、破線が 3 区間以上の折れ線は、1 の覆う割合を、距離の式でなく画素の中の 32 点の覆いで作る（シェーダは `Shaders/LineMask.hlsl`。線分と外接矩形の頂点シェーダは R2 のものを使い、定数は R2 の 64 バイトの後に区間の累計の位置の 32 バイトを足した 96 バイトで、2 つ目の 16 バイトを R2 の破線の 1 組の代わりに最初の部品・端・ずれ・区間の数として読む）。2 と 3 の段は同じ形のまま。
  - 被覆の段: 部品（§5.1 の結合と端: 線分の長方形・結合の三角形と四角形・端の長方形・円）ごとに四角形を 1 つ描き（線分は線分の記録、ほかは部品の記録をインスタンスにする）、ピクセルシェーダが画素の中の決まった 32 点それぞれについて部品の内側かを判定して、内側の点のビットを、描画先と同じ大きさの `R32_UINT` の中間テクスチャに `InterlockedOr` で足す（ピクセルシェーダの UAV。機能レベル 11.0 で使える）。破線は、オンの区間を端の形を付けた長方形か円として判定する。画素の線に沿った範囲（太さの半分と √2 / 2 だけ広げたもの）にかかる区間を画素ごとに 1 回集め（4 つまで）、点ごとにはその区間だけを判定する。5 つ以上かかる画素（周期が太さよりずっと短い模様）は、点ごとに、点の位置の周期とその前後の周期の区間を判定する（同じ直線の上の同じ形の区間は、線に沿って近いものほど点を覆いやすいので、近い周期で足りる）。線分から太さの半分と √2 / 2 より遠い画素は、点を数える前に捨てる部品が辺で接するだけでも、和集合が点の単位で正確なので、切れ目に筋が出ない。同じ折れ線の中で重なる部品も 1 回だけ数える（R2 の MAX と同じく、折れ線は 1 つの形として 1 回だけ塗られる）
  - 32 点の並び: x と y のどちらも 32 段の、行も列も重ならない n-rooks の並びで、点 i は ((i + 0.5) / 32, ((13 i mod 32) + 0.5) / 32)。被覆は立ったビットの数 / 32 で、33 段になる。真の面積との差の上限は、縁の向き 0.1° ごととずれ 512 段を全部走査して（行 R4 の実装の PR）、直線の縁で 0.111、太さ 1 と 2 の帯で 0.109、太さ 0.5 で 0.138、太さ 0.25 で 0.156 だった（最悪はどれも法線が 101〜102° か 281〜282° の、傾き 1/5 付近の浅い縁。(5, 1)/32 が並びの短い格子の向きで、縁と点の列がそろう）。テスト（`LineJoinTests.Samples_DifferFromTheAreaWithinTheBounds`）は 0.5° ごとの走査がこの上限の 0.01 以内に入ることを確かめる。画素ごとの差は線に沿って打ち消し合い、場面 (10) の傾き 1/5 付近の太さ 1 の直線で、画素の列ごとの被覆の和は 1.000〜1.031 だった（うねりは 3 % 以内で、目では見えない）。行 R4 の設計の試作が測った結合の場面（太さ 1 と 6、30°・150° の結合と短い線分の連続）では 0.08 以内だった。円の縁（行 G11 の極座標の台形の弧）では、半径 0.5〜600 の円を画素の中の 64 の中心で走査し、円と画素の正方形が重なる面積（閉じた式）との差の最悪が 0.112 だった（行 G11 の実装の PR、`SectorTests.Samples_DifferFromTheAreaOfACircle`）。最悪は半径 600 の縁の法線が約 101° の所で、直線の縁の最悪と同じ向きである。曲がりが加える差は、この半径の範囲ではほとんどない
  - 距離の式（R2）を部品の和集合へ広げる案は、部品が辺で接する所で、両方の被覆が半分ほどになり、最大値でも半分のまま残る（太さ 6 画素の 30° の結合で、真の面積との差 0.32）。各線分が隣の領域まで伸びて重なる凸の形にする案は、90° を超える角と短い線分の連続で形が外れた（`design-decisions.md`）
  - 色の段は、`R32_UINT` の値の立ったビットの数（`countbits`）/ 32 を覆う割合にする。戻しの段は 0 を書く
  - 外接矩形は、マイターの先まで含めて、有限の点の外接矩形を r · max(`MiterLimit`, √2)（`Miter` のとき）か r · √2（ほかの部品の線。四角の端と点が最も遠い）と、1 画素だけ広げる
  - 中間テクスチャ（幅 × 高さ × 4 バイト。1,920 × 1,080 で 8 MB）は、丸でない線か極座標の台形（行 G11）を初めて描くときに描画先ごとに作り、丸の線だけなら作らない。喪失の後は R8 と同じく作り直す
  - 部品の記録は 32 バイト（点・入る向き・出る向き、種類と使わない 4 バイト）で、線分と別の構造化バッファに置く。28 バイトの記録は、CPU で重なる 16 バイトの半分で写されてストアの転送が止まり、記録の時間の半分を占めた（`docs/benchmarks/r4-lines.md`）。端と結合の種類と破線の区間の累計の位置（最大 8 個）は、折れ線ごとの定数に入れる。シェーダの分岐は折れ線ごとに決まり、画素ごとには変わらない。丸の結合と丸の端の 2 区間以下の線（既定）は、行 R2 のシェーダと定数の値のまま描く
- **グリフ（行 T1）**: アトラスの頁は `R8_UNORM` のテクスチャで、頁ごとに 1 枚。描く前に、Core の頁の書き換えた矩形を `UpdateSubresource` で送る。グリフは 1 つにつき四角を 1 つ描き（頂点は `SV_VertexID` から、インスタンスはグリフの記録: 画面の整数の矩形・アトラスの左上・回転・前乗算した色の 48 バイト。頁は段ごとに束ねるので記録に持たない）、ピクセルシェーダはアトラスを点で読み（補間しない。四角は整数の画素に乗る。回したグリフは回した向きでテクセルを読み、向きは条件の値で選んで分岐しない）、前乗算した色に掛けて `ONE`・`INV_SRC_ALPHA` で合成する。記録の順の中で、続く文字列の命令は、頁か切り抜きが変わるまでまとめて 1 回の `DrawInstanced` にする（シザー矩形は命令ごとなので、切り抜きが変われば切る）。喪失の後は、頁のテクスチャを Core の CPU の頁から作り直す
- **画像（行 G9、Issue #196）**: 常駐キャッシュ（§5.2）の配列は `Texture2DArray`（`R32_FLOAT` と `R8G8B8A8_UNORM`、面 258 × 258、ミップマップは 1 段。段はタイルの側で持つ）。描く前に、そのフレームに送る場所を `UpdateSubresource` で送る（4 MB まで）。タイルは 1 つにつき四角を 1 つ描く（頂点は `SV_VertexID` から、インスタンスはタイルの記録: 画面の 4 つの角（flip と `Extent` の裏返しを含む、平行四辺形）・場所の面の番号・面の中のテクセルの範囲・読み方・色の写しの番号と定数・`Opacity`）。ピクセルシェーダは、nearest なら `Load` で 1 テクセルを、bilinear なら 4 テクセルを読んで補間する。タイルの境で隣のタイルのテクセルが要るので、面は 258 × 258 で、タイルの 256 × 256 の周りに、隣のタイルから写した 1 テクセルの縁を持つ（ラスタの外の縁は端のテクセルを写す）。継ぎ目は縁のない読み方と同じ値になる。数のタイルは、値に原点を足し（§3.6）、変換と t を求め、色の表を `Load` で引く（§4.2）。NaN は透明。RGBA は前乗算した値をそのまま使う。色に `Opacity` を掛けて `ONE`・`INV_SRC_ALPHA` で合成する。四角の端は画素の中心で切り（`SV_Position` の中心がタイルの範囲に入る画素だけ塗る）、隣り合うタイルの継ぎ目は重ならず隙間もない。同じ配列と読み方の続くタイルは 1 回の `DrawInstanced` にまとめる
- **カテゴリの密度の合成（行 R3d1、Issue #499 の決定 3・9）**: カテゴリで分けた層の密度のタイルは、描画先でなく、描画先と同じ大きさの `R32G32B32A32_FLOAT` の中間テクスチャに `ONE`・`ONE` の加算で描き、(c · r, c · g, c · b, c) を足す。層の最後に、compute shader がパネルの範囲の合計の最大（上端 m）を求め、パネルを覆う三角形を 1 つ描いて中間テクスチャを読み、色と不透明度を §5.5.2 の「行 R3d1 のカテゴリの密度の合成」の式で求め、前乗算した色を描画先に `ONE`・`INV_SRC_ALPHA` で合成し、同じ三角形で 0 を書いて戻す（折れ線の 3 回の描き方と同じ形）。中間テクスチャは 1,920 × 1,080 で 33.2 MB で、初めて使うときに描画先ごとに作り、喪失の後は作り直す
- **矩形（行 G3）**: 矩形は 1 つにつき四角を 1 つ描く（頂点は `SV_VertexID` から、インスタンスは矩形の記録: 左上・幅・高さの float 4 つと前乗算した色の float 4 つの 32 バイト）。四角は矩形を外向きに整数の画素へ広げたもの（⌊x⌋ から ⌈x + width⌉）で、ピクセルシェーダは画素の左上（`SV_Position.xy` − 0.5）から §5.1 の ox · oy を求め、前乗算した色に掛けて `ONE`・`INV_SRC_ALPHA` で合成する。続く矩形の命令は、切り抜きが変わるまでまとめて 1 回の `DrawInstanced` にする（グリフと同じ）。記録は動的なバッファに書き、足りなければ 2 倍にする。喪失の後はシェーダとバッファを作り直す。座標は描画先の大きさ（16,384 以下）の float で、整数の端は正確に表せる
- **列の台形（行 G4）**: 台形は 1 つにつき四角を 1 つ描く（頂点は `SV_VertexID` から、インスタンスは台形の 6 つの float と前乗算した色の float 4 つを 48 バイトにそろえた記録）。四角は台形の外接矩形を外向きに整数の画素へ広げたもので、ピクセルシェーダは §5.1 の積分を閉じた式で求め、前乗算した色に掛けて `ONE`・`INV_SRC_ALPHA` で合成する。続く命令は切り抜きが変わるまでまとめる。記録は動的なバッファに書き、足りなければ 2 倍にする。喪失の後はシェーダとバッファを作り直す
- **極座標の台形（行 G11、Issue #145）**: 1 回の呼び出しを、行 R4 の丸でない線と同じ 3 つの段で描く（シェーダは `Shaders/Sectors.hlsl`）。隣り合う台形の境の画素を 1 回だけ合成するためである（§5.1）
  - 被覆の段: 小片（§5.1）は 1 つにつき四角を 1 つ描く（頂点は `SV_VertexID` から、インスタンスは小片の 6 つの float と両辺の向きの 4 つの float を 48 バイトにそろえた記録。中心と前乗算した色は呼び出しごとの定数）。四角は、小片の両辺の半直線の間を、外側の半径に接する直線と内側の半径の弦で切った四角形で、各辺を 1 画素外へ出したもの。幅 π / 16 以下の小片はその中にある。外接矩形にしないのは、細い楔の外接矩形が大きいからである。中心から半径 R まで斜め 45° に延びる楔の外接矩形は約 R² / 2 画素（R = 540 で約 15 万）になる。四角形なら楔ごとに約 R × 3 画素で、1e6 点の area（1,920 × 1,080、2,991 の楔）の四角は合わせて 273 万画素だった（行 G11 の実装の PR）
  - ピクセルシェーダは、行 R4 の 32 点の並びの点ごとに、点が From の辺から時計回りの側で To の辺を過ぎていない（2 つの半平面。幅が π / 16 以下なので足りる）か、半径がその角度での内と外の縁の間に入るかを調べ、入る点のビットを R4 の `R32_UINT` の中間テクスチャに `InterlockedOr` で足す。辺の向きを GPU の sin と cos で求めると、WARP で辺から 0.006 画素外の点が内に数えられた（行 G11 の実装の PR）ので、CPU が倍精度で求めた向きを記録に持たせる
  - 画素の中心が半径の範囲か辺から √2 / 2 より外なら、点を数えずに抜ける（中心の近くで細い楔の四角の余白が重なる所の多く）。縁の半径が角度で変わらず、中心がどの縁からも √2 / 2 より内なら、32 点すべてを立てる。点ごとの判定は、画素の中心の値に点ごとの定数を足す形で、展開したループの積和だけにする。縁の半径が角度で変わる小片（傾いた縁。少ない）は、点ごとに角度を `atan2` で求める別のループにし、画素ごとに 1 回選ぶ。同じループの分岐の中に置くと、コンパイラが `atan2` を全部の点で求めた。ループを分けると、1e7 点の area の 1 フレームの GPU 時間（JIT のスクラッチで 1 回）が 1.96 ms から 0.75 ms に下がった（`.cursor/rules/perf.mdc` の「まれな道は共通のループの外のループに」と同じ）
  - 色の段と戻しの段: 呼び出しの小片の四角（被覆の段の余白に 1 画素足したもの）の外接矩形の和を、切り抜きと重ねた四角を 1 つ描き、R4 と同じく、立ったビットの数 / 32 を前乗算した色に掛けて `ONE`・`INV_SRC_ALPHA` で合成し、次に 0 を書く
  - 中間テクスチャは R4 のものを共有する（描画先ごとに 1 枚、初めて要るときに作る。1,920 × 1,080 で 8 MB）
- **線分ごとの色（行 R3e4、Issue #504 の決定 8、Issue #799 の決定 1・3・4、Issue #810 の決定 2・3・4・6・8〜10）**: 数の色を持つ rule・segment・errorbar（§4.1 の「線分ごとの色」）は、要素を NaN で区切った折れ線にせず（§5.5.3 の「線のまとめ方」）、層の見える要素の記録を 1 回の `DrawInstanced` で描く（Issue #168 のオーナーの決定で線の描き方に線分ごとの色を足すとし、形は spike Issue #516 の Result で決めた。試作はタグ `r3e4-segment-colors-measurement` の `benchmarks/HyperPlot.SegmentColors`）。上の 3 つの段で描かないのは、折れ線の覆う割合に 1 つの色を掛けるので、色の違う要素が重なる画素と、errorbar の縦線と端の線の継ぎ目の画素の色が決まらないためである。
  - **記録**: 要素ごとに 24 バイトで、2 つの端点（float 2 つずつ）、端の線の長さの半分（float。errorbar の `CapWidth` · s / 2、rule と segment は 0）、前乗算した RGBA8（R が下位のバイト）を持つ。rule と segment の端点は線の両端、errorbar の端点は YMin と YMax の端である。errorbar の端の線の向きは層に 1 つで、flip でなければ x の向き、flip なら y の向きとし、層の定数に持つ（Issue #799 の決定 6。縦線に直交する向きは、長さ 0 の errorbar で決まらない）。記録は構造化バッファに置き、毎フレーム書く。131,072 要素で 131,072 × 24 B = 3,145,728 B（3.0 MiB）である。24 B は 16 B の倍数でない（`.cursor/rules/perf.mdc`）ので、記録の段の時間を 131,072 要素で測り（§9）、ストアの止まりが見えたら 32 B にそろえる（Issue #810 の決定 6）
  - **部品と四角**: 部品は、rule と segment が 1 つ（端点を結ぶ線分）、errorbar が 3 つ（縦線、YMin の端の線、YMax の端の線。この順）である。部品ごとに四角を 1 つ描く。頂点は `SV_VertexID` から作り、インスタンスは部品で、要素の番号はインスタンスの番号を層の部品の数で割った商、部品はその余りである。四角は、R2 の覆う割合の段と同じく、部品を太さの半分と 1 画素だけ広げたものである
  - **画素の塗り方**: ピクセルシェーダは、画素の中心から要素のすべての部品までの距離を求める。最も近い部品（同じ距離なら記録の早い部品）の四角だけが画素を描き、ほかの部品の四角はその画素を捨てる。覆う割合は、最も近い距離 `D` での R2 の式 `saturate(0.5 + r − D) − saturate(0.5 − r − D)` で（要素の部品の和集合の覆う割合）、前乗算した色に掛けて `ONE`・`INV_SRC_ALPHA` で合成する。覆う割合が 0 の画素も捨てる。R2 の式は `D` について増えないので、最も近い距離での値は部品ごとの値の最大で、1 つの要素は R2 の MAX の和集合と同じ形になる
  - **重なる順**: どの要素も 1 つの画素に 1 回だけ合成されるので、errorbar の継ぎ目は二重に塗られない。出力の合成は 1 回の描画の中でも図形の順に行われるので、要素は記録の順に重なり、要素を 1 つずつ記録の順に重ねた画像と同じになる（試作 #516 で、GPU の画像は記録の順の基準と合い、逆順の基準とは合わなかった。この順は、D3D11.3 の機能仕様の 4.2 節「Fixed Order of Pipeline Results」が決める。パイプラインの観測できる結果は、仕事を 1 つずつ順に処理した結果と一致し、仕事は入った順に最後まで伝わる。例外は、テッセレーションの頂点の順と、UAV を通した読み書きだけである）。中間テクスチャは使わない。描画の呼び出しは層に 1 回で、要素の数にも色の数にもよらない（3 つの段は折れ線 1 本に 3 回）
  - **試作の結果**（Issue #516 の Result）: rule・segment・errorbar × 不透明 1 と半透明 0.5 × 重なる・接する・密 × 太さ 1 と 3 の 40 場面で比べた。CPU では、要素を 1 つずつ記録の順に重ねた画像と、40 場面すべてで一致した（差 0）。WARP と参照機の GPU では、各チャネルの差は、1 要素の画素で 1 以内、2 要素以下の画素で 2 以内、最大 48 要素が重なる画素で 4 以内（WARP は 3）だった。要素が重なる場面では、記録を逆順にした基準と 10〜255 ずれた。したがって、残る差は順のずれではなく、合成ごとの丸めである。破線、横向きの errorbar（flip）、4W = 7,680 要素の付近、四角の余白を r + 1 より狭くする形は試していない
  - **GPU 時間**（Issue #799 の決定 3、Issue #516 の Result）: 参照機（RTX 3060 Ti）、1,920 × 1,080、太さ 1、不透明、NativeAOT の Release で、16.7 ms ごとに 1,200 フレームを交互に 3 巡測った p50 である。今の製品の描き方は、定数の色で画素列ごとにまとめた 1,920 本の線である（§5.5.3）
    - 全高の rule 131,072 本: この形が 10.23〜10.40 ms（P0）、3 つの段で全要素を 1 色で描く形が 8.31〜8.40 ms（P0）、今の製品の描き方が 1.25〜1.52 ms（主に P8）
    - errorbar 131,072 本: この形が 5.12〜5.22 ms（P5）、3 つの段で全要素を 1 色で描く形が 4.56〜5.12 ms（P5）、今の製品の描き方が 0.09〜0.70 ms
    - 続けて送った回（P0）では、この形が errorbar で 2.30〜2.32 ms、全高の rule で 11.1〜11.2 ms、まとめた線が rule で 0.16〜0.36 ms、errorbar で 0.08〜0.18 ms だった。まとめた線とこの形は多くの組でクロックの段が違い、同じ P0 で比べられるのは続けて送った回だけである
    - 要件 P-3（1 フレーム p95 で 16 ms 以下）: 行 R3e4 の実装の計測（131,072 要素、低いクロックの段を含む 3 巡、`docs/benchmarks/r3e4-segment-colors.md`）で、超えたのは数の色の polar の一周の円（`polar-circle`）だけで、GPU の p95 は 61.4〜62.1 ms だった。ほかの 7 つの場面の数の色の p95 は、直交座標の rule・errorbar・segment が 9.4 ms 以下、polar の放射線・errorbar・混ぜた弧・segment が 13.7 ms 以下である。円の時間は塗る画素の数で説明がつく（1 フレーム約 9.2 × 10⁸ 画素、polar のピクセルシェーダは 1 画素あたり直交座標の約 3 倍）。polar の弧は、要素の数でなく覆う画素の量で抑える（行 R3e5、§5.5.3 の「polar の要素を間引く」。Issue #810 の決定 3・8・14、Issue #829）。polar の要素の数の上限は 131,072 のままである
  - **破線**（Issue #799 の決定 4、Issue #810 の決定 2）: オン・オフ 1 組の破線では、部品ごとの距離を R2 の破線の距離（近い 2 本の破線までの距離）にし、持ち主の部品をその最小で決める（同じ距離なら記録の早い部品）。覆う割合は、最小の距離での R2 の式である。R2 の式は距離について増えないので、最小の距離での値は部品ごとの破線の覆う割合の最大で、要素は部品の破線の和集合になる（上の実線と同じ理由）。破線の位置は、今の折れ線が NaN の切れ目で 0 に戻るのと同じく、部品ごとに 0 から数える。Issue #799 の決定 4 は、持ち主を破線を除いた線分への距離で決めていたが、継ぎ目で、隙間に当たる部品が、ほかの部品の破線が覆う画素を取ってしまう。正確な和集合（すべての部品の破線への最小の距離）と Python で比べると（errorbar、太さ 1 と 3、破線 (4, 2)・(3, 3)・(2, 4)・(6, 3)、端の線の半分の長さ 2・3・6、x の画素の中のずれ 3 通り、YMin と YMax 3 通り、40 × 50 画素）、決定 4 の形は太さ 3 で最大 255（破線 (4, 2)、半分の長さ 2、YMax = 33.7 の端の画素 (20, 34)。正確な和集合は 1、決定 4 の形は 0）、太さ 1 で最大 204 ずれ、§10 の許容に入らなかった。部品が 1 つの rule と segment では 2 つの形は同じである。部品の端に触れるだけの破線（破線の始まりが部品の終わりと同じ位置か、破線の終わりが部品の始まりと同じ位置）は、R2 の距離の道（丸い端のオン・オフ 1 組の破線）では長さ 0 の破線、つまり端の点を中心とする半径 r の円を描き、R4 の 32 点の標本の道では描かない（`InDash` が破線を部品の端で切る。Issue #810 の決定 17）
  - **polar**（Issue #810 の決定 3・8〜12）: polar のパネルでは、伸ばした空間の線は、角度か半径の片方だけが変わるなら放射線か円の弧になり、両方が変わるなららせんになる（§4.4 の「線分の補間」）。rule と errorbar の部品は放射線か弧だけなので、弦の小片に分けず、記録に中心からの角度と半径を持たせ、ピクセルシェーダが弧への距離を式で求める。記録は要素ごとに決まった大きさで、送る量は要素の数で抑えられる（不変条件 2）。らせんになる segment だけは、両端の角度と半径を送り、頂点シェーダが弦を作る。segment の層は、24 B の記録に種類を置く場所がないので、層ごとに読み、全部の segment をこの形で描く（決定 11・15）
    - **記録**: cartesian と同じ 24 B の形で、2 つの端点を描画先の画素でなく、中心からの (θ, ρ)（θ は §4.4 の角度、ρ は半径の物理画素。点 = 中心 + ρ (sin θ, −cos θ)）で持つ。中心は層の定数である。2 つの端点の θ が同じなら部品 0 は放射線、ρ が同じなら弧である（CPU が同じ値を書くので、等しさで分かれる）。errorbar の端の線は部品 0 に直交する: 部品 0 が放射線（theta = x）なら、端の線は ρA と ρB の円の上の、θ ± 端の線の半分の長さの弧で、記録の端の線の値は角度の半分（伸ばした空間の x の半分の長さを角度に写したもの）である。部品 0 が弧（theta = y）なら、端の線は θA と θB の放射線の上の ρ ± 半分の長さで、値は物理画素である。横の rule の円は θA から θA + 2π までの弧（一周）である。131,072 要素で 3,145,728 B（3.0 MiB）で、cartesian と同じである
    - **弧への距離**: 画素の中心 p の中心からの距離を ρp、角度を θp とする。半径 ρ、角度 [θ0, θ1] の弧への距離は、θp が [θ0, θ1] の中（一周を法として）なら |ρp − ρ|、外なら近い方の端の点までの距離である。この距離は弧を太さ 2r で太らせた形の丸い端を与える。放射線の部品の距離は、両端を描画先の画素に写した線分への距離（cartesian と同じ）である
    - **持ち主の部品**: 部品ごとに、その形の距離（放射線は線分への距離、弧は弧への距離。1 組の破線では、それぞれ近い 2 本の破線までの距離）を求め、最小の部品が持ち主である（同じ距離なら記録の早い部品）。放射線と弧が混じっても、比べるのは同じ画素の距離なので、上の cartesian と同じく、覆う割合は最小の距離での R2 の式で、要素は部品の和集合になる
    - **破線**: 弧の上の破線の位置は弧の長さ ρ · (θ − θ0) で測り、部品ごとに 0 から数える。破線の 1 本は、弧の長さの区間を角度に戻した弧である。半周より長い弧（一周の円を含む）では、終わりの先の点が始まりの近くにもあるので、画素の角度を一周ずらした値でも破線と端の形を測り、近い方をとる（行 R3e4 の実装で、一周の円の始まりの端の画素が描かれなかったため）
    - **丸でない端と 3 区間以上の破線**: 標本ごとに、弧の部品では (ρ · (θq − θ0), ρq − ρ) を部品に沿う位置と横切る位置とし、上の R4 の判定（端の形と破線を含めた `InDash`）にかける。butt の端は放射線で切られ、弧の接線に直交するので正確である。square の端は接線でなく弧に沿って r だけ伸びるので、接線に伸ばした形との差は r² / (2ρ) 物理画素以下である（太さ 3、ρ = 540 で 0.002 画素）
    - **四角**: 放射線の部品は cartesian と同じ 1 つの四角である。弧の部品は、角度の幅を n 個の等しい扇に分け、扇ごとに、弧を太さの半分と 1 画素だけ広げた輪の一部を囲む四角を 1 つ描く。n は §4.4 の式で Δr = 0 とした ⌈√(ρ Δθ² / (8ε))⌉（ε = 0.25 物理画素。半径 540 の円で 104）で、外接矩形にしないのは、長い弧の外接矩形はパネルの大部分を覆い、ピクセルシェーダの数が要素の数 × パネルの画素になるためである。インスタンスは要素 × 部品 × S で、S は層の部品の n の最大を CPU が記録で求めた値である。n より後の扇と放射線の部品の 2 番目より後の四角は、面積 0 の四角にして描かない。小片を送らないので、送る量は要素の数で抑えられ、頂点の数だけが要素 × 部品 × S（131,072 本の円で 13,631,488 個の四角）になる。画素を描くのは、持ち主の部品の四角のうち、画素の角度 θp を含む扇のもの（[θ0, θ1] の外の画素は近い方の端の扇）なので、1 つの要素は 1 つの画素に 1 回だけ合成される
    - **らせんの segment**（Issue #810 の決定 3・10・11・15、Issue #816）: 両端の角度と半径がどちらも違う segment は、§4.4 の式の数 n の弦で描く。CPU は弦を作らず、segment を半径の範囲で切った両端の (θ, ρ) と n だけを記録する。頂点シェーダが、弦 k の両端を、θ と ρ を k / n と (k + 1) / n で線形に補間した点 中心 + ρ (sin θ, −cos θ) として作る。数の色の polar の segment の層は、半径か角度が同じ segment も含めて、全部をこの形で描く（§4.4 の式で、放射線は 1 本、弧は弧の数の弦になる。24 B の記録に種類を置く場所がないので、決定 8 の「らせんだけ」を層ごとに読む。決定 11）
      - **数の色**: 記録は上の 24 B の形で、2 つの端点に (θ, ρ) を持ち、端の線の値の場所に、層の中でのその segment の最初の弦の番号（前の segment の n の和）を float のビットのまま持つ。インスタンスは層の弦の総数である。頂点シェーダは、最初の弦の番号がインスタンスの番号以下で最も後の segment を、記録の二分探索で求める。ピクセルシェーダは、segment の弦のうち画素から到達（R2 の距離では r + 0.5、32 点の標本では端の形の r √2 か r に 0.7072 を足したもの）の中にありうる弦だけへの距離を求め、最も近い弦（同じなら早い弦）の四角だけが塗る（Issue #810 の決定 20）。到達の外の弦は、持ち主になるのが到達の中に弦がないときだけで、そのときは画素を描かないので、絵は全部の弦を見る形と同じである。丸でない端と 3 区間以上の破線では、同じ弦ごとに 32 点の標本を照らす。1 組の破線の位置は、定数の色と同じ閉じた式で求める
        - **見る弦の求め方**: 角度の刻み δ を [−π, π] に戻すと（点は変わらない）、|δ| < π の弦 k の点の角度は θ_k と θ_(k+1) の間にあり、半径は c min(ρ_k, ρ_(k+1))（c = cos(δ / 2)。小さい半径の弦が内側から抑える）から max(ρ_k, ρ_(k+1)) の間にある。画素 p から到達 D の中の点は、ρp > D なら p の角度の ± asin(D / ρp) の中（ρp ≤ D ならどの角度も）、半径は ρp ± D の中にある。どちらも k について線形なので、半径から k の範囲が 1 つ、角度から周ごとに k の範囲が 1 つ決まり、その重なりだけを見る。δ < 0 は角度を反転して同じ式にする。δ を戻すのは見る周の数を減らすためで、戻さなくても弦 1 本までのずれは下の広げに入る。角度が変わらない放射線の segment は、角度が届くかで半径の範囲の全部か無しになる。どの範囲も、float の丸めに弦 1〜2 本だけ広げる。1 画素の仕事は、到達の中にありうる弦の数（周の間が到達より狭いらせんでは、重なった周の数 × 数本）で、segment の弦の数によらない。8 弦までの segment は、範囲を求めるより全部の弦を見るほうが安いので、全部を見る（どちらも同じ絵になる）
      - **定数の色**: 層は上の折れ線の 3 つの段のままで、segment の和集合を MAX か OR で作り、1 回だけ合成する。線分の記録 20 B に、両端の (θ, ρ) と、長さの場所に最初の弦の番号のビットを持つ。インスタンスは層の弦の総数で、頂点シェーダは同じ二分探索で segment を求める。丸い端で実線かオン・オフ 1 組の破線なら被覆の段（R2 の距離）、そのほか（上の「丸でない端と 3 区間以上の破線」と同じ条件）は R4 の 32 点の標本で描く。破線の位置に要る、segment の始まりから弦 k の始まりまでの長さは、頂点シェーダが閉じた式で求め、弦の数によらず一定の仕事にする。角度の刻みを δ、半径の刻みを d、s = 2 sin(δ / 2)、p = |d| √(1 − s² / 4) とすると、弦 i の長さは √(p² + (s m_i)²)（m_i は弦の中央の半径）である。その和を、m についての積分と Euler–Maclaurin の 1 項で書く。円の弧（d = 0）と放射線（s = 0）では正確で、3 周のらせん（ρ は 6 から 44 画素、400 弦、約 473 画素）で、弦の長さの和との差は、Python で倍精度で 4e-10 画素、段ごとに float32 に丸めて 6e-5 画素だった。式が弦の和に近いのは、弦が PolarMap の弦の数の式（ε = 0.25）の細かさのときで、その式の数で 64 弦までの無作為な 30,000 本の segment（角度の差は 20 周まで、半径は 0〜540 画素）で、差は倍精度で最大 2.0e-5 画素だった。粗い弦では離れ、1 rad の弦 3 本（ρ は 10 から 40）で 0.005 画素ずれ、標本 1 つの側が変わった。定数の色の頂点シェーダは、8 弦までの segment では式を使わず弦の長さを足す（8 項まで）。数の色のピクセルシェーダは、画素が見る弦の並び（周ごと）の最初の弦までを式で求め（最初の弦が弦 0 なら 0）、そこから先は弦ごとに弦の長さを足す。8 弦までの segment は弦 0 から見るので、長さはいつも弦の長さの和になる。弦ごとに式を求めていたときより、16 本の 8,192 弦の数の色の破線のらせんで p50 が 1.97 ms 短い（`docs/benchmarks/r3e4-segment-colors.md`）
      - **共通**: 弦の継ぎ目は丸い結合で、層の `Join` は使わない（決定 10）。R2 の距離の道（丸い端の実線とオン・オフ 1 組の破線）では、弦の線分の和集合がそのまま丸い結合と丸い端になる。R4 の 32 点の標本の道では、継ぎ目が足すのは丸い結合の扇（SVG 2 §13.5.6）だけである。扇は、継ぎ目から r の中で、前の弦の終わりより先、次の弦の始まりより手前の点で、継ぎ目の後の弦が受け持つ。弦ごとの両端に円を置く形にしないのは、破線の端が継ぎ目のすぐ先にあると、円が破線の端より最大 r 先まで塗るためである。16 弦の放射線（弦 2.25 画素、破線 (3, 2, 1, 2)、butt）で、継ぎ目の 0.5 画素先で終わる破線は 0.5 画素長く塗られ、継ぎ目ちょうどで終わる破線は、倍精度の参照では長さ 1e-14 の切れ端が円を持って、正確な被覆の 0/32 に対して 23/32 になった。隣の弦の向きの差は、domain の中の円で 2π / 104 ≈ 0.06 ラジアンで、丸い結合ととがった結合の外の端の差は r (1 / cos(0.03) − 1) ≈ 0.0005 r 画素である。segment の両端だけが層の `Cap` を持つ。弦の点の sin と cos は、GPU の組み込みでなく、θ から π/2 の倍数を 3 つに分けた定数で引き（Cody と Waite の形）、[−π/4, π/4] の級数で求める（Issue #810 の決定 21）。組み込みの精度は GPU の作り手で違い、WARP の組み込みでは、半径 34 画素のらせんの破線の端が約 0.01 画素ずれ、§10 の許容（1 要素の画素で 1）を超えた。級数ならどの GPU でも同じ絵になる。数の色の polar-segment の場面で、組み込みより p50 が約 0.14 ms 長い（`docs/benchmarks/r3e4-segment-colors.md`）
      - **送る量と四角**: 送る量は segment 1 つに 24 B（数の色）か 20 B（定数の色）で、要素の数で抑えられる（不変条件 2）。四角の数は弦の総数（segment 1 つに 8,192 まで）で、前の小片の形と同じである。数の色のピクセルシェーダが見るのは画素の近くの弦だけである（上の「見る弦の求め方」）。GPU 時間は `docs/benchmarks/r3e4-segment-colors.md` の「polar の segment の形」にある
  - **カテゴリの x**（Issue #810 の決定 4）: カテゴリの x の数の色の rule と errorbar は、数の色のカテゴリの x の bar（§4.1）と同じく、行ごとに 1 要素を記録する。x はその行のカテゴリの位置（dodge では群の中の位置）で、行の番号の順に重ねる。行の総数が 131,072 を超える層は、行 R3e3 から §5.5.3 の「行 R3e3 の大きなデータの道」で描く（それまではコンパイルの例外だった）
  - **丸でない端と 3 区間以上の破線**（Issue #799 の決定 5・7）: `Cap` が `Butt` か `Square` の層と、破線が 3 区間以上の層も、この形で描く。画素を塗るのは、上と同じく画素の中心に最も近い部品（同じ距離なら記録の早い部品）の四角だけで、ほかの部品の四角はその画素を捨てる。覆う割合は、距離の式でなく R4 の 32 点の標本（上の「丸でない結合と端」）で求める。標本それぞれを、要素のすべての部品（端の形と破線を含めた R4 の形）と照らし、覆われた点の数 / 32 を前乗算した色に掛けて、1 回だけ `ONE`・`INV_SRC_ALPHA` で合成する。中間テクスチャは使わない。R4 のシェーダは 1 つの部品を照らすが、この形は 1 画素で 32 点を要素の部品すべて（多くて 3 つ）と照らす。この形は試作していない。行 R3e4 の実装の試験で、要素を 1 つずつ記録の順に重ねた CPU の基準と比べて確かめる
- **切り抜き**: `SetClip` はシザー矩形（`RSSetScissorRects`）にする。プロットのパネルは軸に沿った整数の矩形なので、シェーダに手を入れず、どの画素も遅くしない。XylemUI はシェーダの中で距離で切り抜く（変換のかかった矩形のため、`QuadShaders.cs` 88〜89 行目）
- **インスタンスの送り方**: 線分の記録は動的なバッファ（`D3D11_USAGE_DYNAMIC`）に `Map`（`D3D11_MAP_WRITE_DISCARD`）で毎フレーム書き、足りなければ 2 倍にする（XylemUI と同じ、`D3D11Renderer.cs` 1993〜2009 行目）。1 系列の M4 は最大 4W 点なので、送る量は画素数で抑えられる（要件 R-1）
- **デバイスの喪失**: HRESULT を返す呼び出しで `DXGI_ERROR_DEVICE_REMOVED`・`DXGI_ERROR_DEVICE_RESET`・`DXGI_ERROR_DEVICE_HUNG`・`DXGI_ERROR_DRIVER_INTERNAL_ERROR` を受けたら（XylemUI の `HResults.cs` 15〜20 行目と同じ 4 つ）、バックエンドを「喪失」にし、その呼び出しは `GpuDeviceLostException` を投げる。`RemovedReason` は `GetDeviceRemovedReason` の値で、それが `S_OK`（理由がまだ出ていない）なら受けた HRESULT にする。`ClearRenderTargetView` と `CopyResource` は HRESULT を返さないので、`EndFrame` が `GetDeviceRemovedReason` を 1 回呼んで検査する。これで、塗りつぶしだけのフレームでも、喪失はそのフレームの終わりで見える。フレームを開かずに tick を飛ばす道のために、`FramesInFlight` も、数が 1 以上なら `GetDeviceRemovedReason` を 1 回呼び、取り除かれていれば同じく `GpuDeviceLostException` を投げる（PR #705（17eb152）が入れる。§5.2、§8.4 の「飛ばすもの」）。`GetData` と `CreateQuery` の答えも同じ確かめに通す（上の「GPU の先行」の「数え方」と「数えないフレーム」）。黙って作り直して続けると、描画先の中身が失われたことが呼び出し側に伝わらない。次の `BeginFrame`（`Clear` や `ReadPixels` が中で始めるフレームを含む）で、デバイスを作り直し（`Shared` はハードウェア、作れなければ WARP。`Create(useWarp: true)` は WARP）、まだ破棄されていない描画先をすべて記述から作り直し、透明（`0, 0, 0, 0`）に塗る。D3D11 は新しいテクスチャの中身を決めていないので、塗らないと作り直しの直後の `ReadPixels` の値が決まらない。前の中身は失われるので、呼び出し側が描き直す。喪失の状態で `CreateRenderTarget` を呼ぶと、`BeginFrame` と同じ作り直しを先に行う。喪失の状態の `EndFrame` は何もしない。作り直しが失敗したら `InvalidOperationException` を投げ、喪失のままにして、次の `BeginFrame` でまた試す。行 R2 からは、パイプラインの物（シェーダ・状態・動的なバッファ・中間テクスチャ）も作り直し、行 G9 からは常駐キャッシュの記述子をすべて捨て、見えるタイルを Core の段から送り直す（§5.2）

| 状態 | 意味 | 移る先 |
| --- | --- | --- |
| 使える | デバイスがある | 喪失（4 つの HRESULT のどれか）、破棄 |
| 喪失 | デバイスを解放し、描画先の記述だけを持つ | 使える（`BeginFrame` か `CreateRenderTarget` の作り直しが成功）、喪失（失敗）、破棄 |
| 破棄 | すべて解放した | なし（どの呼び出しも `ObjectDisposedException`） |

- テストは、HRESULT を検査する場所と `GetDeviceRemovedReason` に internal の差し込み口を置き、喪失の HRESULT と理由の両方を返させる。実際のデバイスの喪失は、テストで決まった形に起こせない（XylemUI も HRESULT を直接与えるテストだけを持つ、`HResultsTests.cs` 23〜36 行目）

### 5.4 層の合成と差分描画

POC の層の構成を引き継ぐ（要件 R-5）。層のテクスチャでの合成は行 I2b で作る（マウスを動かしただけのフレームを作るのは I2b のホバーとクロスヘアで、P-6 もそこで測る。Issue #282 の決定 2、Issue #337 の決定 1）。それまでは、どのフレームもすべての層を描画先に描き直す。

表は POC の層の分け方で、行 I2b で下の「行 I2b の形」の 2 層にまとめた（Issue #347 の決定 1）。

| 層 | 内容 | 描き直す契機 |
| --- | --- | --- |
| 背景 | 背景・グリッド・軸の線 | 大きさ・DPI・ビュー範囲・テーマの変化 |
| データ | パネルごとのプロット本体と注釈（行 I4a） | ビュー範囲・データの版・エンコーディング・注釈の変化 |
| インタラクション | ホバーの強調、クロスヘア、選択範囲 | 入力（マウスの移動など） |
| オーバーレイ | 目盛りのラベル、凡例、ツールチップ、タイトル | ビュー範囲・ホバーの内容・配置の変化 |

- **行 I2b の形（Issue #347 の決定 1）**: 上の 4 層を 2 層にまとめる
  - **残す層**: 背景・データ・オーバーレイのうちガイド（軸、凡例、タイトル）を、描画先と同じ大きさのテクスチャに 1 枚で描いて残す
    - 注釈（行 I4a、Issue #382 の決定 8）: データの層をすべて記録した後に、注釈を並びの順に、パネルで切り抜いて記録する（`Panel` の割合が 0〜1 の外でもパネルの外には描かない）。注釈の `Panel` の番号が描くパネルの外なら、そのフレームでは描かない（仕様が変わってパネルの数が減ることがあるので、例外にしない。決定 7）。残す層に入る。ドラッグで動いている間は、動かした値が変わるたびに残す層を描き直す（記録の道を 1 つにする。重さは §9 で P-1 と比べる）
    - 注釈の描き方: 点は軸ごとに、`Data` は主の、`Data2` は二次のスケールのビュー（§6.2）で、`Panel` はパネルの矩形でその軸の画面の向き（§4.1 の注）に写す。flip は `Data` も `Panel` も軸の向きのまま写し（x が画面の縦）、polar は点を極の変換で写して線は 2 点の間を真っすぐ引く。線は折れ線、矩形は 4 本の縁の折れ線と塗りの矩形（polar の `Panel` の矩形も画面の矩形）、テキストは整形のキャッシュ（§5.6）の文字列、マーカーは `DrawMarkers`（行 R3f から。それまでは円が扇形、正方形が矩形、十字が 2 本の折れ線。§5.1 の「行 R3f の形」）。太さと大きさは DIP に倍率を掛ける
  - **毎フレーム描く層**: インタラクション（クロスヘア、ホバーの印、ツールの枠）とツールチップ。ホバーの分はエンジンがホバーの状態から描き、ツールの枠はツールの `Overlay` が描く（§6.5「ホバー」）
  - **マウスだけのフレーム**: 残したテクスチャを描画先へ写し、その上に毎フレーム描く層だけを描く
  - **全部を描き直すフレーム**: ビュー、データの版、仕様、大きさ、テーマ、暫定の表示が変わったフレームは、残す層を描き直して残し直す
  - パネルごとに分けないのは、ズームとパンでは全部のパネルが描き直しになり、マウスだけのフレームでは分けても写す量が変わらないからである
  - バックエンドには、テクスチャへ描く口と、テクスチャを描画先へ写す口を足す（§5.2）
  - **残し方と見分け方（行 I2b の実装、Issue #351）**:
    - 全部を描き直すフレームは、残す層を描画先へそのまま描く。毎フレーム描く層に描くものがあれば、それを描く前に描画先を層のテクスチャへ写して残す（`Copy`）。描くものがなければ残さない。止まったプロットに 2 枚目のテクスチャと写しを持たせないためである。暫定のフレームは次のフレームも描き直すので残さない
    - 層のテクスチャは、最初に残すときに描画先と同じ大きさで作り、描画先の大きさが変わったら捨てる
    - 次のフレームが写すだけで済むのは、残したフレームと比べて、仕様が同じオブジェクト、倍率、各パネルのビュー（アニメーションの途中の値）、プロットが読むすべての列の版の和（ラスタの値の列を含む）、描画先の大きさ、デバイスの番号（§5.2）が同じで、残したフレームが暫定でないときである。テーマは仕様に含まれる。行 R3c から、プロットの選択の版（そのプロットの選択が変わるたびに増える数。リンクで写った選択も、写されたプロットの選択の変化である。Issue #471 の「設計を書きながら決めた細部」）も比べる。point の層の生の点と密度の強調は残す層に描くので（§6.4 の「散布の強調」）、選択が変わったフレームは残す層を描き直す（Issue #471 の決定 6）。`SetPlot`・`SetFigure`・`Resize` の後は描き直す
    - 写すだけのフレームは、計画の記録・配置・M4 をしない。失敗の知らせ（`WorkFailed`）と暫定の判定（`IsProvisional`）は、描き直した前のフレームのものが続く
    - アプリが列を書き換えたときもこの比べで描き直すので、マウスを動かしただけのフレームが古いデータを写すことはない
- ズーム・パン中はデータ層を毎フレーム描き直す。そのためデータ層の仕事が画面の大きさで抑えられていること（§5.5）が前提になる
- 合成は前乗算アルファで行う。WPF の要素と重ねるため、描画先も前乗算アルファである
- 3D のパネルのデータ層は、色と一緒に深度のテクスチャを持つ（層を写すときに深度も残すのは行 K2 から。Issue #509 の決定 40）。カメラが動いている間は、2D のズーム・パン中と同じく毎フレーム描き直す

### 5.5 大規模描画の経路

#### 5.5.1 時系列: M4

（行 G10 の flip では、x のデータが縦の軸なので、以下の「画素の列」は「画素の行」、W は H と読む。M4 は x のデータの軸に沿った画素で区切るだけで、横か縦かを知らない。§4.4）（行 G11 の polar では、以下の「画素の列」は伸ばした空間の沿う向きの画素、W は沿う向きの画素の数（theta = x なら外周の L、theta = y なら半径の画素）と読む。§4.4）

画面の 1 画素の列ごとに、その列に入る要素の first・last・min・max の 4 点を取り、4 点を順に結ぶ折れ線を描く。各画素列の中で値が通る範囲と、隣の列との接続が元の折れ線と同じになるので、ラスタ化の結果が変わらない（Jugel ら 2014, "M4: A Visualization-Oriented Time Series Data Aggregation"）。

- 1 系列の頂点は画面の幅 W に対して最大 4W。転送量は点の数によらない（要件 R-1）
- 画素列の境界の要素の位置は、等間隔の X なら計算で、そうでなければ二分探索で求める。min / max はピラミッドの問い合わせ（§3.3）で求め、first / last は境界の 2 要素を直接読む
- 1 画素列に入る要素が 4 以下になったら、生の要素の線分を描く。M4 は見た目を変えないので、切り替えの継ぎ目は見えない
- area・band・step も同じ抽出（min / max の包絡）で描く
- 計算は CPU で行う。系列が多いときは、ワーカーで系列ごとに分けて並列に行う（§8.1 のフレーム内の並列）

```csharp
public static class M4
{
    public static int MaxPointCount(int pixelColumns);  // 4W + 2
    public static M4Result Extract<TX, TY>(Column<TX> x, MinMaxPyramid<TY> y, ScaleOrigin origin,
        ReadOnlySpan<double> boundaries, Span<M4Point> destination, M4Options options = default)
        where TX : unmanaged, INumber<TX> where TY : unmanaged, INumber<TY>;
    public static M4Result Extract<TY>(UniformColumn x, MinMaxPyramid<TY> y, ScaleOrigin origin,
        ReadOnlySpan<double> boundaries, Span<M4Point> destination, M4Options options = default)
        where TY : unmanaged, INumber<TY>;
}

public readonly record struct ScaleOrigin(long X, long Y);   // 行 D2: X と Y の原点（列の単位、§3.6）
public readonly record struct M4Options(M4Gaps Gaps);   // 既定は Break
public enum M4Gaps { Break, Connect }
[Flags] public enum M4Roles : byte { None = 0, First = 1, Min = 2, Max = 4, Last = 8, Raw = 16, Before = 32, After = 64 }

public readonly struct M4Point
{
    public long Index { get; }        // Y の列の要素の位置
    public double X { get; }          // X の原点からの差 d(x)（§3.6）
    public double Y { get; }          // Y の原点からの差 d(y)
    public M4Roles Roles { get; }
    public bool BreakBefore { get; }  // 前の点とつながない（NaN の切れ目）
}

public readonly struct M4Result
{
    public int Count { get; }          // destination に書いた点の数
    public bool IsProvisional { get; } // できていないチャンクに当たった列がある
}
```

- **原点**（行 D2、Issue #11）: `origin` は X と Y の原点で、`boundaries` と出力の `M4Point.X` / `.Y` はすべて原点からの差 d（§3.6）である。原点は必須の引数で、既定値を持たない。日時の列を原点なしで渡すと黙って精度を落とすので、呼ぶ側が原点を選ぶことを型で見せる。原点が 0 なら、`double` の値は差を取らない値と同じになる
- **境界**: `boundaries` は W + 1 個（W ≥ 1）の、有限で狭義に増加する `double` で、X のデータの単位の、X の原点からの差で書く。画素列 k は半開区間 [b_k, b_{k+1}) で、b_W ちょうどの要素は範囲の外である。区切りは描画側が画素へ写すのと同じ変換で作る（Jugel ら §4.1）。非線形のスケール（log・symlog・pow と `IScale`、§4.2）は、スケールの空間で等間隔の境界を `Inverse` でデータの単位へ戻し、原点 0 で渡す（行 G2）。time は linear と同じく、原点と差で渡す。論文の式 (2) の round は鍵が w + 1 個になるので採らない。条件を満たさない `boundaries` は `ArgumentException`
- **X**: 境界 b の要素の位置は、d(x(i)) ≥ b を満たす最小の i である。d は §3.6 の差で、v について単調非減少なので、`Column<TX>` の単調性はそのまま差の単調性になる。x(i) は、`double` の `UniformColumn` なら `GetValue(i)`（FMA の 1 回の丸め）の値で、d(x(i)) = `GetValue(i) − (double)origin.X`。整数の `UniformColumn` なら d(x(i)) = `(double)((Int128)start + i · step − origin.X)` で、正確な差を 1 回だけ丸める。総当たりのテストも同じ値で判定する。`UniformColumn` では ⌈(b − d(start)) / step⌉ で求めた i から、d(x(i)) を確かめながら正しい位置まで前後へ歩いて直す。割り算と FMA は丸めが違い、ふつうは 1 つずれるだけだが、刻みが開始値の ulp より小さい列（値が同じまま続く）では推定が 1 より大きくずれうるので、1 回の修正に限らない（PR #89 のレビュー）。`Column<TX>` では、チャンクの統計の `Last`（単調）の上の二分探索でチャンクを決め、その中を二分探索する（境界ごとに O(log N)）。`Column<TX>` は単調非減少で NaN がないこと。抽出は、すでに計算された X のチャンクの統計だけを読み（O(チャンク数)）、自分では計算しない。初回に計算すると X の全体を走査し、フレームの経路が O(N) になるからである（不変条件 2）。すべてのチャンクの統計がそろっていれば単調性を確かめ、そうでなければ `InvalidOperationException`。そろっていなければ、境界の位置を要素の上の二分探索（O(log N) の読み出し）で求め、単調性はまだ確かめず、結果を暫定にする。X の統計は `PlotWorkerPool.PrecomputeStats` で先に計算させる（オーナーの決定、2026-10-28、PR #19）。X と Y の長さが違えば `ArgumentException`
- **出力**: 列ごとに first・min・max・last を位置の順に書く。同じ要素が複数の役割を持つときは 1 点にまとめ、役割を `Roles` に重ねる（重複した位置を返さない）。要素のない列には何も書かない。暫定の結果だけは例外で、暫定の min / max を範囲の端の要素の位置に置くので、`First` / `Last` と同じ `Index` で Y の違う点が並ぶことがある。X と Y は原点からの差 d にして書く（行 D2。`long` の Y も、Y の原点の近くでは 2^53 を超えても正確で、正確な差を 1 回だけ丸める）。±∞ の Y はそのまま書き（d(±∞) = ±∞）、描く側が扱う
- **範囲の外の点**: b_0 より前の最後の要素（`Before`）と、b_W 以上の最初の要素（`After`）を 1 つずつ足す。線を画面の端まで届かせるためで、Jugel らの問い合わせ（範囲の内側だけ）にはない。該当する要素がなければ足さない
- **NaN（`Break`、既定）**: 書こうとした要素が NaN なら書かず、次に書く点に `BreakBefore` を立てる。つまり、境界の要素が NaN なら隣の列とつながない。min / max は NaN を除いた値である。すべて NaN の列は何も書かず、次の点に `BreakBefore` を立てる。列の中の min と max は常につなぐ（1 画素の幅の中なので、切れ目は描いても見えない）
- **NaN（`Connect`）**: NaN を無視してつなぐ（SciChart の `DrawNaNAs` の ClosedLines にあたる）。first / last は、列の中の最初と最後の NaN でない要素で、すべて NaN のバケットを NaN でない値の数で飛ばして探す。ピラミッドのできていないチャンクでは生データを走査せず、`Break` と同じく境界の要素を使って暫定にする
- **暫定と要求**: ピラミッドのできていないチャンクに当たった列があれば、結果に `IsProvisional` を立て、そのチャンクの構築を要求する（§3.3）。統計もまだないチャンクだけに当たった列は、min / max を書かない（first / last の境界の要素は書く）。チャンクの統計は位置を持たないので、暫定の min は範囲の最初の要素、max は最後の要素の位置に置き、Y は統計の値の差 d にする（その位置の要素の値と限らない）
- **min / max**: 各列の min / max と、その要素の位置は、§3.3 の誤差のない問い合わせで求める
- **メモリマップの初回**: first / last は列ごとに境界の要素を生データから読む。1e9 点の `float` のファイルを全体表示すると、境界の要素は約 2 MB ごとに 1 つで、1 フレームに約 2W のページを別々に触る。ページキャッシュに載る前の 1 フレームの時間は、P-1 とは別に行 B1 で測る（§9 の「冷えた 1 フレーム」）。水準 1 のバケットに first / last も持つ案（メモリは約 6.7%、P-8 の内）は、行 B1 の計測で却下した（`design-decisions.md`）。ページキャッシュから追い出された後に M4 が生データを読む分は、参照機で 1 フレーム約 0.2 s（3,840 ページ、1 回だけで、その後はキャッシュに載る）で、追い出しはメモリが足りないときだけ起きるので、メモリを常に払う得がない。冷えたファイルを開いた直後の最初のフレームは、構築でディスクを読むワーカーと並んで約 0.6 s かかる（`docs/benchmarks/b1-data-layer.md`）。ファイルを開いて 1 回だけ起き、要件にこの場面の目標がないので、このままにする（オーナーの判断、2026-10-28）
- `destination` が `MaxPointCount(W)` より短ければ `ArgumentException`。抽出は確保しない（不変条件 3）

**系列ごとの並列（行 S1）**: 複数の系列の M4 を、ワーカーのプールで系列ごとに並べて抽出する入り口（§8.1）。

```csharp
namespace HyperPlot;                          // Core

public sealed class M4Batch
{
    public int Count { get; }
    public int Add<TX, TY>(Column<TX> x, MinMaxPyramid<TY> y, M4Point[] destination, M4Options options = default)
        where TX : unmanaged, INumber<TX> where TY : unmanaged, INumber<TY>;   // 系列の番号を返す
    public int Add<TY>(UniformColumn x, MinMaxPyramid<TY> y, M4Point[] destination, M4Options options = default)
        where TY : unmanaged, INumber<TY>;
    public void Clear();
    public M4Result GetResult(int series);     // 最後の抽出の結果
    public Exception? GetError(int series);    // 最後の抽出で投げた例外、なければ null
}

public sealed class PlotWorkerPool
{
    public void Extract(M4Batch batch, ScaleOrigin origin, double[] boundaries);   // 全系列が終わるまで待つ
}
```

- 系列は 1 度登録し、フレームでは `Extract` だけを呼ぶ。系列ごとの仕事の構造は `Add` で作るので、`Extract` は確保しない（不変条件 3）。境界はすべての系列で同じ（1 つのパネルの画素列）で、ワーカーが読むので配列で渡す。原点（行 D2）もすべての系列で同じ（1 つのパネルの x と y の軸）で、値の型なので確保しない
- **行の区間の系列**（行 G7c、Issue #168。internal）: 系列は、列の全体の代わりに行の区間 [s, e) で登録できる。M4 は、区間の外の行がないものとして引く: X の境界の探索を [s, e) に絞り、`Before` と `After`（§5.5.1 の上）は区間の中で探し、Y の最小・最大は列の全体に作ったピラミッドに区間で問い合わせる（`GetMinMax` は任意の区間を正確に返す、§3.3）。区間の端の点は、区間の外の点と線でつながない。X は区間の中で非減少であればよい（行 G6b で直した、Issue #242。ファセットの長い形のデータは、パネルごとに時刻が始まり直す）: 境の探索は区間の中の要素の二分探索で、前の境の位置から探し（列の全体の系列は今までどおりチャンクの統計で探す）、非減少の検査は区間が覆うチャンクの統計と端の 2 つのチャンクの区間の行から作り、列の版ごとに覚える。公開の `M4.Extract` と `M4Batch.Add` の形は変えない（区間は分けた系列のための internal の口）。カテゴリで分けた系列の速い道である（§5.5.3）
- 各系列の抽出は `M4.Extract` と同じ結果を出す。出力の配列は系列ごとで、`MaxPointCount(W)` より短ければ、その系列の失敗（`ArgumentException`）になる
- 系列を 1 つの仕事にし、1 系列を画素列の範囲で分けない。系列が少なくてコアが余るときも分けない: 行 S2 の計測で、1 系列のフレームの CPU の p95 は 4.4〜5.8 ms で P-1 の内だった（`docs/benchmarks/s2-e2e.md`、オーナーの判断 2026-10-29）。P-1 を割る場面が出たら考え直す
- 引数: `batch` と `boundaries` が null なら `ArgumentNullException`。境界は、系列に配る前に `Extract` が 1 回だけ、`M4.Extract` と同じ条件（2 個以上、有限、狭義に増加）で検査し、外れれば `ArgumentException` を投げる（W = 1,920 で 1,920 回の比較）。呼び出し側の誤りを、全系列の失敗としてでなく 1 つの例外として見せるためである。系列ごとの失敗は、出力の長さ・ピラミッドの破棄・X の単調性など、系列に固有のものだけになる。プールが破棄されていれば `ObjectDisposedException`。`Shared` は使える
- `GetResult` と `GetError` の番号が範囲の外なら `ArgumentOutOfRangeException`

#### 5.5.2 散布: 密度タイルと生の点

point の層（`PointLayerSpec`、§4.1）は、行 R3a で生の点を、行 R3b1 で密度を描く。行 R3a の間は、1e7 点までの散布を描く。行 R3b1 から、行の数の上限はない。

| 行 | 作るもの |
| --- | --- |
| R3a（Issue #431） | point の仕様とビルダ、`DrawMarkers`、2 つの道（CPU の道と索引の道）、生の点の常駐、CPU の道のヒットテスト |
| R3f（Issue #448） | 大きさと形を列から決めるチャネル（`SizeBy`・`ShapeBy`）、そのスケールと凡例、形の追加（下の「大きさと形のチャネル」） |
| R3b1（Issue #462） | 密度タイルの常駐と描画（画像の命令 `DrawImage` に乗せる）、画面内の点の数での切り替えと利用者の指定、色の写像、索引ができるまでの粗い密度、上限のセルと疎なセル、1e7 行の例外を外す（下の「行 R3b1 の密度と切り替え」） |
| R3b2（Issue #472） | ブロックごとのかき混ぜと、見えるブロックだけの描画、重なりと予算での密度への切り替え、予算を超える `Points` の層の間引き、ページの読み出しをワーカーに移すこと、セルの数の上限、予算が満ちたフレームの走査（下の「行 R3b2 の重なりと予算」） |
| R3c | 索引の道と密度のヒットテスト、選択した点の強調 |
| R3d1（Issue #499） | カテゴリの密度の順によらない合成（下の「行 R3d1 のカテゴリの密度の合成」） |
| R3d2（設計は Issue #499） | エンコードの列の並べ直し、索引の道の数の列の `ColorBy` と `SizeBy`、数の色の層の密度（下の「行 R3d2 のエンコードの列」） |
| R3d3（設計は Issue #499） | 色と形の番号を常駐の点のエンコードに詰め、1 つの層をパネルごとの 1 つの索引で描くこと、索引の保管庫（下の「行 R3d3 の 1 つの索引と保管庫」） |
| R3e1 | point のカテゴリの x（band の真ん中に置く、§4.2 の「行 R3e1 のカテゴリの位置」、Issue #504 の決定 10）。131,072 行を超えたら索引の道で、番号を数の x として入れる（下の「2 つの道」の「行 R3e1 のカテゴリの x」、Issue #800 の決定 2）。y はカテゴリを取らず、縦に並べるときは flip で描く（Issue #504 の決定 3） |
| R3e2 | 索引の道の polar（下の「索引の道の polar（行 R3e2）」） |

**2 つの道（行 R3a、Issue #431 の決定 3・25）**

- 道は層ごとに選ぶ。層の行の数（分ける前。X の列の長さ）で決める。segment と rect の上限と同じく、総数で決める（§5.5.3）。部分ごとに選ぶと、1e7 行を 256 のカテゴリに分けた層は、どの部分も 131,072 点以下なので、毎フレーム 1e7 点を写すことになる（PR #432 のレビュー）。ファセットのパネルも同じである。パネルの行を集めた列は層の列より短いので、道は、列をパネルの列に替える前の層の列で決める（`LayerPlan.Marked`。PR #443 のレビュー）
- **CPU の道**: 層の行の数が 131,072（`LayerPlan.MaxElements`）以下なら、segment や rect と同じく、記録のたびにすべての点を倍精度で画素へ写し、`DrawMarkers` に記録する。派生データを作らないので、最初のフレームから描ける。カテゴリの `ColorBy` とファセットで分けた部分（`SplitPlan`、§5.5.3 の「分けた系列」と同じ）も、flip と polar（`PolarMap.Map`。パネルの外と穴の中の点は描かない。text と同じ）も、ほかの Geom と同じ写し方である
- **索引の道**: 層の行の数が 131,072 を超えたら、分けた後の部分ごとに、その部分の x と y に空間タイル索引（§3.4）を作る。点の少ない部分にも作る（部分の数の上限は下）。Morton 順の写しを GPU に常駐させて、頂点シェーダで画素へ写す。部分は、`SplitPlan` が行を集めた列か、列の行の範囲なので、索引の入力（列と行の範囲）にそのままなる。カテゴリの色は、部分ごとに 1 つなので、索引の道でも描ける。行 R3d3 から、カテゴリの `ColorBy` と `ShapeBy` では部分に分けず、部分はファセットのパネルだけになる（下の「行 R3d3 の 1 つの索引と保管庫」）
- **行 R3e1 のカテゴリの x**（Issue #800 の決定 2）: カテゴリの x の point も、層の行の数で道を選ぶ。131,072 行を超えたら、番号を数の x として索引に入れる。band の真ん中は番号の一次式（§4.2 の「行 R3e1 のカテゴリの位置」）なので、索引の道は数の x と同じく、x を一次式で画素へ写す。その係数を、スケールの写しの代わりに band の始まり・step・幅から作る。番号 −1 の行は描かない（CPU の道と同じ）。ヒットテスト・選択・密度への切り替えも、数の x の索引の道と同じで、`SeriesHit` の x は番号である（CPU の道と同じ）
  - **番号の列**（Issue #800 の決定 5）: 索引に入れる番号は、ワーカーがカテゴリの列から 1 度だけ作る `float` の列（1 行 4 B、番号 −1 は NaN）で、列が生きている間持つ。カテゴリの列は変わらないので、作り直さない。2^30 行で 4 GiB で、カテゴリの列そのもの（`int` の番号、1 行 4 B）と合わせて 1 行 8 B になる。`float` が番号を丸めずに持てるのは 2^24 までなので、カテゴリが 2^24（16,777,216）を超える列を x に持つ 131,072 行を超える point は、層の番号とカテゴリの数と上限を書いた `ArgumentException` にする（コンパイルの検査、§4.8）。番号の列は 1 つの `float` の配列なので、行が `Array.MaxLength`（2,147,483,591）を超える層も、層の番号と行の数と上限を書いた `ArgumentException` にする（同じ検査。PR #827 のレビュー）
- 描く順は、CPU の道が行の順、常駐の点が Morton 順である。行 R3d2 までの索引の道の部分は色が 1 つなので（下の「見た目」）、重なった半透明の点の結果は順によらない。行 R3d2 の数の列の色と、行 R3d3 の 1 つの索引に入ったカテゴリの色では、1 つの部分の点が違う色を持つので、重なった半透明の点の色は描く順（写しの順と下の「ページの中の並び」）による。順は索引で決まるので、同じ入力からは同じ画素になる

**上限と例外（行 R3a、決定 5・6・12）**。どれもコンパイルの検査（§4.8）で、層の番号と数と上限を書く。型は、segment と rect の上限と同じ `InvalidOperationException` である。

- 層の行の数が `RawThreshold`（1e7）を超える: 「密度は行 R3b」（行 R3a の間。行 R3b1 で外す。行の数の上限はない）
- 索引の道の層の部分（カテゴリ × ファセットのパネル）が 64（`MaxIndexedParts`）を超える: 「行 R3d」（決定 31）。行 R3d3 で外し、ファセットのパネルの上限 256 だけが残る（Issue #499 の決定 14、下の「行 R3d3 の 1 つの索引と保管庫」）。索引は、点の数によらず、水準 0〜8 の点の数（699,048 B、§3.4）を持つ。64 の部分で約 45 MB、256 で約 179 MB、6 パネル × 256 カテゴリの 1,536 で約 1 GB になる（PR #432 のレビュー）。カテゴリの多い大きな散布は、1 つの索引で点ごとに色を付ける行 R3d3 の形で描く。数の列の `ColorBy` と `SizeBy` の例外は、行 R3d2 で外した。今の例外の文（コードの文字列）の「行 R3d」は、行 R3d3 が残りの例外を外すときに消える。この節の「行 R3d」の鉤括弧は、今の文字列の引用である
- polar のパネルの層の行の数が 131,072 を超える: 「行 R3e2」（行 R3e2 から、1e7 を超えるときに要件 G-7 を書いた例外。下の「索引の道の polar（行 R3e2）」）
- 131,072 行を超える層の x か y が保存された列でない（`UniformColumn`）: `ArgumentException`
- カテゴリの x: 行 R3e1 から、point のカテゴリの x は、どちらの道でも取る（上の「行 R3e1 のカテゴリの x」、Issue #800 の決定 2）。索引の道では、カテゴリが 2^24 を超える列を `ArgumentException` にする（同じ所の「番号の列」、決定 5）。カテゴリの y は行 R3e1 の後も取らず、ほかの Geom と同じ検査で `ArgumentException` にする（縦に並べるときは flip で描く、Issue #504 の決定 3）
- 行 R3d1 から: カテゴリの `ColorBy` で分けた層の `DensityMap`: 層の番号を書いた `ArgumentException`（下の「行 R3d1 のカテゴリの密度の合成」）。行の数によらず確かめる
- `Position`（identity のほか）と `Stat` と `FillBy` は取らない。`Size` は 0 より大きく 512 以下、`Opacity` は 0 以上 1 以下、`Shape` は名前のある値

**見た目（行 R3a、決定 6・8）**

- 色は、`Color`、なければ系列の色（カテゴリで分けた部分はパレットの色）。数の列の `ColorBy` は、CPU の道でも索引の道（行 R3d2 から。下の「行 R3d2 のエンコードの列」）でも、プロットの色のスケール（sequential か diverging）で点ごとに写す（rect の要素ごとの色と同じ。NaN の点は描かない）。`Opacity` は、どの色にもアルファとして掛ける
- 大きさと形は層で 1 つである。`Size`（DIP）に倍率 s を掛けた直径で描く。列から決めるチャネル（`SizeBy`・`ShapeBy`）は下の「大きさと形のチャネル」（行 R3f）
- 凡例の見本は、層の形と色の印である（大きさは行の高さまで）。カテゴリの凡例とカラーバーは、ほかの Geom と同じ

**大きさと形のチャネル（行 R3f、Issue #448）**

- `SizeBy`（数の列）は点ごとの直径を、`ShapeBy`（カテゴリの列）は点ごとの形を、プロットのスケール（§4.2 の「行 R3f の大きさと形のスケール」）で決める。point の層だけが持つ。`SizeBy` があれば層の `Size` を、`ShapeBy` があれば層の `Shape` を、点を描くのには使わない
- **CPU の道**（131,072 行以下）: 記録の段で、点ごとに直径と形を求めて `DrawMarkers` の点ごとの形（§5.1）に渡す。色と同じく、見える層の全部の点を写す。直径は、スケールの直径（DIP）に倍率 s を掛ける。`SizeBy` の値が NaN の点と、`ShapeBy` のカテゴリが欠けた点（null）は描かず、ヒットテストにも出ない（数の列の色と同じく、その点の画素を NaN にする。欠けたカテゴリには形がないため。PR #457 のレビュー）。大きさは、部分の行だけを読む（行の続きの部分が層の列をそのまま読むとき、列の全部ではなく、その続きだけ。PR #457 のレビュー）。`ShapeBy` は層を分けない: カテゴリの番号を点ごとに読んで形を引く。カテゴリの `ColorBy` が層を部分に分けていても（`SplitPlan`）、部分の中の点が自分の形と大きさを持つので、色のカテゴリと形のカテゴリの組に上限はない。集めた部分とファセットのパネルは、`SizeBy` と `ShapeBy` の列も集める
- **索引の道**（131,072 行を超える層）: 常駐の点（12 バイト）は大きさと形を持たないので、1 つの部分は 1 つの形と 1 つの直径で描く。行 R3d2 から、大きさは点ごとのエンコード（4 B）で運び、行 R3d3 から、形の番号もそこに詰めて部分に分けない（下の 2 つの節）。下の 2 つの項目は、それまでの形である
  - `ShapeBy` は、カテゴリの `ColorBy` と同じく層を部分に分ける。カテゴリが欠けた行は、どの部分にも入らず描かない（CPU の道と同じ）。`ColorBy` がないか、同じ列なら、形のカテゴリごとの部分。`ColorBy` が別のカテゴリの列なら、行のある「色のカテゴリと形のカテゴリの組」ごとの部分（ファセットの grid が行と列の組で分けるのと同じ鍵、§5.5.3）。部分の数え方と上限は行 R3a のまま（組 × ファセットのパネルで 64 まで、超えたら「行 R3d」。行 R3d3 で外す）
  - `SizeBy` は、行 R3d2 から点ごとのエンコードで運ぶ。`ShapeBy` やカテゴリの `ColorBy` で分けた層は、部分ごとに、集めた行の列からエンコードを作る
- **ヒットテスト**（CPU の道、§6.3）: 判定は行 R3a のままで、XY のモードの「点の半径」が、その点の直径の半分になる。形は見ない（どの形も円として扱う）
- **凡例**: §4.6 の「形と大きさの凡例」。層のラベルの行の見本は、層の `Shape` と `Size` の印のままである（`ShapeBy`・`SizeBy` の値は、それぞれの凡例が示す）

**索引の持ち主（行 R3a）**

- 行 R3d3 までの形（行 R3d3 からは、下の「行 R3d3 の 1 つの索引と保管庫」の保管庫が持つ）: 索引は、部分の計画（`IndexedPointPlan`）が自分で持つ。計画が最初に `Poll` されたときに `BuildSpatialIndex` を呼び、計画が捨てられるとき（`Release`）にスナップショットを返して索引を `Dispose` する。見た目だけが変わった仕様は計画を使い回すので（§4.8 の `SameLooks`）、色や大きさを変えても索引は作り直さない
- 行 R3a は、保管庫（最初の設計の `SpatialIndexStore`。ピラミッドの保管庫と同じ形）を作らなかった。同じ x と y を 2 つの層が描く場面も、図の 2 つのプロットが同じ列を描く場面も、行 R3a の計測になかったからである。行 R3d3 で作る（Issue #499 の決定 13。下の「行 R3d3 の 1 つの索引と保管庫」）。1e9 点の索引の構築は、確定の公開まで 45〜145 秒かかるので（要件 P-15 の行 C3a の計測。一様 44.6〜58.3 秒、塊 122.6〜144.2 秒、`docs/benchmarks/c3a-spatial-index.md`）、図の中で同じ列を描くたびに作り直さない
- x と y は保存された列（`Column<T>`）である。等間隔の列（`UniformColumn`）を x か y に持つ 131,072 行を超える層は、列の名前を書いた `ArgumentException` にする。索引の構築は、2 つの列の要素の型を引数に取るので、列が自分の型で構築を呼ぶ（`ISpatialColumn`。NativeAOT の発行で警告は出ない）
- 範囲は渡さない（索引が列から求める）。ワーカーは 1 つの索引に最大 8 本（§8.1）
- 1 つの層の部分の索引は、1 つずつ順に作る（層を作る 1 回の仕事の中の部分が、構築中の索引を 1 つ覚えて共有する。`SpatialIndexing`）。部分の数（64 まで。行 R3d3 からはパネルの数で 256 まで）も、そこで数える。構築の間のカウンタ（12.6 MB、§3.4）が、部分の数だけ同時に要らないようにするためである。そのため、色のカテゴリで分けた層では、後の部分の粗い密度が、前の部分の完全な構築を待つ。行 R3b1 の計測（PR #529、`docs/benchmarks/r3b1-density.md`）では、1e8 点の塊を 8 カテゴリに分けた層で粗い密度が出るまで 7.6〜8.0 秒かかった（1 つの層なら 0.4〜0.8 秒。層は全部の部分にスナップショットがあるときに描く）。1e9 点は要件 P-15 の「いちばん粗い密度は 10 秒以内」を超える見込みで、測っていない。行 R3d3 で、色と形のカテゴリでは部分に分けず 1 つの索引で描くことで解く（Issue #499 の決定 23、下の「行 R3d3 の 1 つの索引と保管庫」）。それまでは限界とする（オーナーの決定、2026-11-14、Issue #485 の Decision）。`SplitPlan` が行を集めた部分の列はメモリの上にあるので、その索引は一時ファイルを作らない（一時ファイルができるのは、メモリマップの列の行の範囲をそのまま使う部分だけである）

**索引ができるまでと、失敗（行 R3a、決定 9）**

- 索引の道の部分は、スナップショットが `Full` になるまで描かない（`LayerReadiness.Pending`）。暫定の印が立ち、ホストは `ProvisionalChanged` で知る。ヘッドレスは `WhenComplete()` を待つ（§4.8）
- 列の版が変わったら、保管庫が索引を作り直す。新しい索引ができるまで、前のスナップショットを描いて暫定の印を立てる（`LayerReadiness.Previous`）
- **構築の失敗**（§3.4 の「失敗」。一時ファイルを作れない、メモリを確保できない、利用者の `IScale` の例外）は、ピラミッドの失敗と同じ扱いにする（§4.8）。エンジンは、その層を失敗にして描かず、`WorkFailed` を 1 回出す。失敗は層の全体で、ほかの部分の索引ができていても描かない。暫定の印は、失敗した層のためには立てない。列の版が進んだら、もう一度作る（§3.4 の規則 4）。ヘッドレスの `Render` は、索引の `Fault` の例外を包まずに投げ直す
- 粗い密度（`CoarseDensity`）での代わりの表示は行 R3b1（下の「行 R3b1 の密度と切り替え」）

**常駐のセルとページ（行 R3a、決定 26・30）**

- **セル**: 点の位置の基準は、点の並びではなく、四分木のセルごとに持つ。常駐のセルは、点の数が 32,768（`CellCapacity`）以下の最大のセル（親は 32,768 を超える）で、それより上で葉になったセルは葉がそのままセルになる。セルは Morton 順で互いに重ならず、写しの全部を並びの順に覆う。スナップショットは、`Full` になったときに、セルの表（最初の点、点の数、角のスケールの空間の差、広がり）を 1 度作る。セルの数は、索引の表の行の数（1e7 点の `float` で最大 50,000）より多くならない
- **点**: 常駐の点は 12 バイトで、`uint` が 3 つである。セルの中の x の位置、y の位置（セルの広がりを 2^32 に分けた目盛り。角からの差を倍精度で求め、広がりで割って 2^32 を掛け、切り捨てる）と、セルの番号である。`SpatialSnapshot.ReadBlock(long first, Span<ResidentPoint> points)` が、写しの `first` 番目から書く
- **ページ**: GPU に置く単位は、写しの 65,536 点の並び（786,432 バイト）である（§5.1 の「生の点のページ」）。最後のページは残りの点だけの大きさで置く。記録のたびに、画面にかかるセルの点の範囲をページの番号に直し、まだ常駐していないページをキャッシュに求める。「画面にかかるセル」は、セルの箱が、ビューを各辺で印の届く幅だけ広げた範囲にかかるセルである。届く幅は、直径（`Size` × 倍率の物理画素）の半分に 0.5 画素を足した値で、頂点シェーダが印に置く四角の広さと同じである。これを軸ごとにデータの単位に直して比べる。中心がビューの外にあっても、印がプロット領域の画素にかかる点は、CPU の道と同じく描く（Issue #583、PR #582 のレビュー）。行 R3b2 で見えるブロックだけを描くまでは、ページを丸ごと描いたので、縁の外のセルの点も、同じページに画面にかかるセルがあれば描かれていた。印の形は、どれも直径の四角に収まる（§5.1 の「行 R3f の形」）。点の印に縁の線はないので、線の幅は足さない。`SizeBy` を持つ層は、届く幅を、大きさのスケールの範囲の上端の直径から取る（行 R3d2、Issue #553）。ヒットテストが答える点（§6.3）は、描く点とは別に決める（Issue #569）。画面にかかるセルが 1 つでもあるページは、丸ごと 1 回描く（画面の外の点も頂点シェーダを通る。1 ページで 65,536 点まで。行 R3b2 から、見えるブロックだけを描く。下の「行 R3b2 の重なりと予算」）。値を定義域に留める軸（`Clamp`）では、その軸でビューの外にあるセルも、画面にかかるものとして扱う。その点は、CPU の道と同じく、ビューの端に描くからである（PR #443 のレビュー）。1 フレームに送るのは 4 MB（全部の点のページで 5 ページ）までで、残りは次のフレームに回る。常駐していないページがある間は、常駐しているページだけを描いて、暫定の印を立てる（1e7 点は 153 ページ、120 MB で、31 フレームほどで全部が常駐する）。カテゴリで分けた層は、どれかの部分のページが残っている間、暫定である（`SplitPlan` が部分の印を伝える）
- **ページの中の並び**（Issue #438）: ページの k 番目の点は、写しのそのページの (k × 104,729) mod n 番目の点である（n はページの点の数。104,729 は n より大きい素数なので、どの点も 1 度ずつ現れる）。`PointPages` が、読み出した点をこの順に並べ替えてから渡す。行 R3b2 から、並べ替える単位はページではなくブロック（512〜32,768 点。行 R3b3 から、部分の行の割合で部分ごとに決まる）である（下の「行 R3b2 の重なりと予算」の「ブロック」）。下の計測は、行 R3a のもので、1 つの部分の層の値である
  - 写しの順（Morton 順）では、隣の点が 1 画素以内にあり、続けて描く印がほぼ同じ画素に重なる。この順のままだと、GPU 時間が長かった（GPU の中の理由は確かめていない。下）。1e7 点・直径 6 画素・アルファ 0.6・一様の全体表示の GPU 時間（p50）は、写しの順で 15.6〜15.9 ms、ページの中を並べ替えると 11.3〜12.0 ms だった（JIT の Release、RTX 3060 Ti、1,920 × 1,080、フレームの間隔 16.7 ms）
  - 並べ替える範囲を変えて測った（同じ場面、p50）: 16 点ごと 15.8 ms、256 点ごと 15.9〜16.1 ms、4,096 点ごと 14.5〜14.7 ms、ページ（65,536 点）ごと 11.3〜12.1 ms。ページをまたいで広げると遅くなった（4 ページをまとめて 18.3 ms、16 ページで 18.8 ms、全部で 20.9 ms）。乱数での並べ替えと歩幅での並べ替えは同じだった（12.1 ms と 12.0 ms）。範囲と時間の関係は単調でなく、GPU の中の理由は確かめていない。ページごとに取ったのは、測った中で最も速く、ページの外に手を広げないからである
  - 並べ替えたので、ページの一部だけを描く形（写しの順の、見える最初の点から最後の点まで）は取れない。描いても色は同じである（1 つの部分は 1 つの色で、同じ色の重ね合わせは順によらない。丸めの差は 1 チャネルで 6 まで）。行 R3d2 と R3d3 で点ごとに色が違っても、ページは丸ごと描くので、順は索引で決まったままである。行 R3b2 から、ページの一部を描くが、範囲はブロックの境で切るので、描く点の順は同じ入力から同じに決まる。かき混ぜる単位をブロックに変えたときの、WARP のゴールデン画像（`points-indexed`、`points-indexed-shapes`、`points-selection`）の前との差は、1 チャネルで最大 6・7・5 だった（Issue #577。画像は描き直した）
  - 点が重なる場面は、並べ替えても 16.7 ms に入らない（中央の塊を直径 6 画素で全体表示、8 つの部分を直径 6 画素で全体表示。§9）。行 R3b2 で、8 つの部分の層はブロックで収まり、中央の塊は、GPU 時間の予測（点の数・印の面積・最大のビンの式）が境目以上になって密度に切り替わる（下の「行 R3b2 の重なりと予算」の「`Auto` の切り替え」。Issue #462 の決定 3 の「点の数 × 印の面積」は、測った場面を分けられないので使わない）
- 読み出しは、フレームのスレッドが行う。量は 1 フレーム 4 MB（327,680 点）で抑えられる（不変条件 2）。写しがページキャッシュにない場合（メモリマップの列の索引。写しは一時ファイル）は、読むフレームがディスクを待つ。行 R3b2 の試作で測ると、フレームの CPU 時間の p95 が 22.9〜232.6 ms になったので、行 R3b2 から、写しはいつもワーカーが読み、フレームのスレッドは写しを読まない（下の「行 R3b2 の重なりと予算」の「ページの読み出し」）
- 予算（256 MB、約 2,200 万点）は、ページの中身のバイトで数える。点の少ない部分のページは、その点の数だけを数える。予算に入らないページは描けず、暫定の印が残る。行 R3b2 から、キャッシュを使う全部のバイトの合計が予算を超えると、`Auto` の層は要るバイトの大きい順に密度に切り替わり、それでも超えるときは `Points` の層が見える各ブロックの先頭の割合を描く（下の「行 R3b2 の重なりと予算」）。行 R3b1 までは、`Auto` の層は画面内の点の数だけで切り替わり、`Points` の層は Morton の順に入る分だけ描く

**GPU での写し方と精度（行 R3a、決定 11・30）**

- **セルの表**: 記録のたびに、すべてのセルについて、軸ごとに 3 つの値を倍精度で求めて表にし、動的なバッファで送る（1 つ 24 バイト。1e7 点で最大 1.2 MB）
  - 基準の目盛り a（`uint`）: ビューの下端のセルの中の位置を、0 から 2^32 − 1 に留めた値。画面にかかるセルでは画面の中の位置、かからないセルではセルの端になる
  - 基準の画素（`float32`）: 目盛り a の位置を、CPU の `CartesianTransform` の因子（domain の幅からパネルの幅への拡大、反転、パネルの端）で写した画素
  - 倍率（`float32`）: 1 目盛りの画素の数（セルの広がりの画素 ÷ 2^32。反転の軸は負）
- **頂点シェーダ**: 点のセルの番号で表を引き、軸ごとに「基準の画素 + (点の目盛り − a) × 倍率」を求める。差は `uint` のまま引き（大きい方から小さい方を引いて符号を付ける）、それから `float32` にする。flip は x と y の入れ替えの印、値を定義域に留める軸（`Clamp`）は画素を留める範囲として渡す。4×4 の行列は使わない（公開の `SetTransform` は、行 K1 で作る）
- **精度**: 誤りは 3 つの和である。目盛りへの切り捨て（セルの広がりの 2^-32 まで）、差を `float32` にする丸め（差の 2^-24 まで。画面の中の点は基準から 1 画面以内なので、2,000 画素 × 2^-24 ≈ 0.0001 画素）、基準の画素の丸め（パネルの中か端の値なので同じ程度）。画面の中の点の誤りは、セルの広がりが 2^31 画素（1,920 画素の画面の約 110 万倍）以下なら 0.5 画素以下である。x と y の拡大の度合いが違っても、軸ごとに同じことが言える
- 画面の外の点は、差が大きいので丸めが大きくなるが、誤りは基準からの距離の 2^-24 までで、画面の中へは入らない
- **限界**: セルの広がりが 2^31 画素を超えるまで拡大すると、点は目盛りに寄る。一様な 1e7 点（セルは水準 5）では、全体表示から 3,600 万倍の拡大である。点の密なところはセルが小さいので、もっと深くまで持つ。行 R3a は、それより深い拡大でも同じ形で描く（倍精度で写す道は持たない）
  - 「密なところはもっと深くまで持つ」のは、32,768 点を超える塊だけである。32,768 点以下の小さな塊は、まわりの疎な点と一緒に大きなセルに入ったままになる。たとえば、あるセルの 30,000 点のほとんどが、セルの幅の 3,000 万分の 1 の中に固まっているとき、その塊を画面いっぱいに拡大すると、セルの広がりは約 2^36 画素で、1 目盛りは約 13 画素になり、30,000 点が 13 画素おきの格子に寄って描かれる（PR #432 のレビュー）。同じ値に近い点が数千〜数万点固まっているデータを、その塊まで拡大したときだけ起きる。目盛りの基準を常駐のセルでなく葉（4,096 点以下）に取れば、寄る点は 4,096 点までに減るが、採らない。セルの表が葉の数（1e7 点で最大 50,000）になり、試作ではフレームの CPU 時間が p50 で 0.14〜0.22 ms から 0.54 ms に増えた。点が重なる場面は 16.7 ms を超えていて、足せる時間がない（`docs/benchmarks/r3a-points.md` の「目盛りの基準」、Issue #438）
- 前の 2 つの形は取らない（PR #432 のレビュー）。原点を 65,536 点の並びごとに取る `float32` の差は、並びが塊の縁で遠くの外れ値と塊の点を一緒に持つので、塊を拡大した画面で数万点が 1 画素以上ずれる。原点をセルの角に取る `float32` の差と、広いセル（2^23 画素を超える）を CPU で写す形は、x だけを深く拡大した画面で、縦に並んだセルがどれも広くなり、CPU で読む点が抑えられない（一様な 1e7 点で x だけ 14 万倍に拡大すると約 156,000 点。縦の線に点が並ぶデータでは数百万点）
- シェーダは `Markers.hlsl` の 1 つで、頂点シェーダが 2 つ（記録の点、常駐の点）、ピクセルシェーダが 1 つである

**試作の計測（行 R3a の設計、Issue #431）**。設計の前に、常駐の点の描画と索引の構築を試作で測った（参照機、RTX 3060 Ti、1,920 × 1,080、JIT の Release）。試作は、12 バイトの点（セルの角からの `float32` の差 2 つとセルの番号）、セルの角の表を毎フレーム作って送る、65,536 点ごとに 1 回の `DrawInstanced` で 153 回、の形で、セルは 32 × 32 の 1,024 個、切り抜きは 1 つである。上の整数の形（決定 30）は、実装の最初に同じ試作で測った（下の「整数の形」、Issue #438）

| 場面（1e7 点） | フレームを続けて流す: GPU 時間（p50 / 最大） | フレームの間を 30 ms 空ける: GPU 時間（p50 / 最大） |
| --- | --- | --- |
| 直径 2 画素、不透明、一様 | 7.0 ms / 8.6 ms、7.1 ms / 7.7 ms | 10.4 ms / 12.6 ms |
| 直径 2 画素、アルファ 0.6、一様 | 7.0 ms / 7.4 ms | 測っていない |
| 直径 6 画素、不透明、一様 | 9.0 ms / 9.3 ms | 測っていない |
| 直径 6 画素、アルファ 0.6、一様 | 9.0 ms / 9.5 ms、9.1 ms / 9.5 ms、8.9 ms / 10.5 ms | 10.7 ms / 11.7 ms、10.4 ms / 11.7 ms |
| 直径 6 画素、アルファ 0.6、一様、セル 50,176 個 | 9.2 ms / 9.7 ms | 11.4 ms / 12.5 ms |
| 直径 2 画素、不透明、中央の塊 | 7.2 ms / 7.7 ms | 測っていない |
| 直径 6 画素、アルファ 0.6、中央の塊 | 10.1 ms / 10.1 ms | 測っていない |
| 直径 6 画素、アルファ 0.6、一様、4 倍に拡大 | 7.2 ms / 7.6 ms | 測っていない |
| 直径 6 画素、アルファ 0.6、中央の塊、8 倍に拡大 | 7.6 ms / 7.9 ms | 測っていない |

- GPU 時間は、タイムスタンプの問い合わせ（`LastFrameTime`）の値である。続けて流す実行は 1 回（300 フレーム）につき 14〜18 フレーム、間を空ける実行は 170〜220 フレームの標本である
- **GPU のクロック**: 続けて流す実行は 1,905〜1,965 MHz、間を空ける実行は 1,575〜1,695 MHz だった（`nvidia-smi`、直径 6・アルファ 0.6・一様の 1 回ずつ）。60 fps のアプリは GPU が空く時間を持つので、間を空ける実行の値（10.4〜11.4 ms、最大 12.6 ms）で見る。要件 P-4 の 16.7 ms に対して、残りは約 4 ms である
- **フレームの CPU 時間**（セルの表を作って送る、153 回の描画の呼び出し）: 間を空ける実行で p50 0.25〜0.31 ms、p95 0.50〜0.65 ms。セルが 50,176 個のときは p50 0.54 ms、p95 1.1 ms。続けて流す実行では、フレームの CPU 時間が GPU 時間と同じ値になった（7.0〜10.1 ms）。前のフレームの GPU の仕事を待っているためで、間を空けるとこの待ちはなくなった
- 画面の外の点も頂点シェーダを通る。4 倍と 8 倍に拡大した場面でも 7.2〜7.6 ms かかるので、GPU 時間の約 7 ms は 4 × 10^7 個の頂点の分である
- 1e7 点を 1 つの構造化バッファ（120 MB）に置いた。バッファを作る時間は 20〜35 ms だった。1e6 点（直径 6 画素、アルファ 0.6）は 0.87 ms / 0.89 ms だった
- 最初の試作（1 点 8 バイト、原点 1 つ、1 回の `DrawInstanced`）は、続けて流す実行で、直径 2 画素が 7.3 ms / 7.6〜8.6 ms、直径 6 画素が 9.8〜9.9 ms / 10.4 ms だった。セルの表を引く形にしても、GPU 時間は増えていない
- 1e7 点の索引の構築（メモリマップの列、ワーカー 15 本）は、`Full` の公開まで、一様な分布で 0.15〜0.27 秒（6 つの構築）、塊の分布で 0.83〜0.89 秒（2 つの構築）だった
- **整数の形**（Issue #438、2026-11-12）: `float32` の差の形と整数の形を、同じ実行ファイルで交互に 3 巡測った（セルの表は 1 つ 24 バイト、フレームの間は 16 ms、1 回 300 フレームで標本は 270 フレーム）。直径 6 画素・アルファ 0.6・一様の GPU 時間は、`float32` の差が p50 10.67〜10.77 ms・p95 11.28〜11.45 ms、整数が p50 10.66〜10.67 ms・p95 11.25〜11.42 ms。直径 2 画素・不透明は、p50 10.31〜10.74 ms と 10.31〜10.49 ms。中央の塊は p50 10.90 ms と 11.03 ms（p95 11.44 ms と 11.94 ms、最大 12.16 ms）。2 つの形の差は、巡の間のゆれ（p50 で 0.1〜0.4 ms）の中にある。フレームの CPU 時間は p50 0.14〜0.22 ms（セル 50,176 個で 0.54 ms）。GPU のクロックは、ほとんどの標本が 1,300〜1,600 MHz 台だった。整数の形にしても GPU 時間は増えていないので、形は変えない
- 試作で測っていないもの（行 R3a の実装の場面で測る、§9）: 索引から作ったセルとページ、NativeAOT の値、ページの読み出しの時間

**行 R3b1 の密度と切り替え**（Issue #462）

| 層の描き方（`Draw`） | 描くもの |
| --- | --- |
| `Auto`（既定） | 行 R3b1 の間: 画面内の点の数がしきい値（`DensityThreshold`、既定 1e7）を超えたら密度、しきい値の 0.8 倍を下回ったら生の点。その間は前のフレームの描き方のまま。行 R3b2 から: 生の点で描いたときの GPU 時間の予測（点の数、印の面積、最大のビンの式）が 14.1 ms 以上のときと、キャッシュを使う全部のバイトの合計が予算を超えるときに密度。`DensityThreshold` は生の点の数の上限として残り、0.8 倍の帯はどの条件にも付く。1 つのパネルに重なる `Auto` の層は、予測と点の数をパネルの和で比べる（下の「行 R3b2 の重なりと予算」の「`Auto` の切り替え」と「重なる層の和」）。Issue #680 の実装から、予測を、同じキャッシュを使う計画の tick の和で比べる（下の「tick の時間の和」） |
| `Points` | いつも生の点（行 R3a の索引の道） |
| `Density` | いつも密度 |

- **道**: 密度は索引の道（131,072 行を超える層）だけにある。CPU の道の層は、画面内の点が 131,072 以下なので、`Auto` ではいつも生の点で、`Density` を指定しても生の点で描く（検査はしない。密度タイルを作る索引がないため）。polar のパネルの索引の道（行 R3e2）も密度を持たず、同じく生の点で描く（下の「索引の道の polar（行 R3e2）」）
- **画面内の点の数**: 部分ごとに、`SpatialSnapshot.Count`（§3.4）に画面の矩形と、セルの幅が 1 物理画素ほどになる水準を渡し、上限（`Inside + Touching`）を求める。層の部分の上限の和をしきい値と比べる（部分ごとには切り替えない。1 つの層は 1 つの描き方）。上限なので、生の点がしきい値を超えて描かれない。行 R3b2 から、この和は、予測時間の式の点の数にも使う（和 ÷ 1e7。下の「行 R3b2 の重なりと予算」の「`Auto` の切り替え」）。行 R3b2 から、和はファセットの全部のパネルの部分で取り、層の描き方はパネルをまたいで 1 つである（同じ所の「ファセットのパネル」、Issue #600 の実装）。行 R3b2 から、1 つのパネルに `Auto` の層が重なるときは、重なる層の和をしきい値と比べる（同じ所の「重なる層の和」、Issue #563）。「1e7 点まで生の点」だけの条件は、8 DIP より大きい印では 16.7 ms に入らなかった。数え方の仕事は、画面の周の画素の数に比例し、点の数によらない（§3.4）。行 R3c から、`Count` は矩形を索引の範囲で切る（§3.4 の「範囲で切る」、Issue #471 の決定 3）。画面がデータの範囲の外に出ると上限は 0 になり、`Auto` の層は生の点で描く（何も見えない）。行 R3b1 の間は、範囲と重ならない矩形の `Count` が端の目の列のセルを数えたので、画面がデータの範囲の外に出ると上限が大きく出て密度に切り替わることがあった（どちらで描いても何も見えないので、行 R3b1 はそのまま使った。PR #463 のレビュー）
- **入れ替わりを抑える**: 密度へは上限がしきい値を超えたフレームに、生の点へは 0.8 倍を下回ったフレームに切り替える。層の計画が前の描き方を覚える。仕様が変わったら（`Draw`・しきい値・列）、覚えた描き方を捨てて数え直す。行 R3b2 から、帯は予測時間と予算の条件にも付く（予測時間は、14.1 ms の 0.8 倍の 11.28 ms を下回り、最大のビンを 4 倍にした予測時間も 14.1 ms を下回ったら戻る。下の「行 R3b2 の重なりと予算」の「入れ替わりを抑える」）。行 R3b5 から、時間の条件で密度に替わった層は、点の数の戻りに帯を使わず、しきい値そのものと比べる（下の「クロックを追う比」の「密度に替わった理由」、Issue #759 の決定 23）
- **水準の選び方**: タイルの水準 L のビンの幅は、データの空間で範囲 × 2^-(L+8) である。x と y のそれぞれで、ビンの幅が 1 物理画素以上になる最も深い水準を選び、2 つの軸の浅い方を使う。選んだ水準で画面にかかるセルのタイルを `DensityTiles.TryGetTile` で引く。その水準のタイルがないセル（点が `DensitySplit` 以下の疎なセル、水準 24 より深いセル）は、いちばん深い祖先のタイルの、そのセルにかかる部分を描く（ビンが画素より大きく、塊に見える）。祖先のタイルもないセルは、表の葉の点の数を、葉のセルの大きさの 1 つの塗りで描く
- **広さで正規化する**（PR #463 のレビュー。単位はオーナーの決定、2026-11-13、Issue #464）: 1 つのフレームに、画面の上の広さが違うビンが混ざる。選んだ水準のビン、k 水準浅い祖先のビン（4^k 倍の広さ）、葉の塗り（葉のセルの広さ）があり、分けた層では部分ごとにデータの範囲が違うので、選んだ水準のビンの広さも部分ごとに違う（1/4〜4 倍）。点の数のまま写すと、同じ密さでも広いビンほど濃くなり、上端 m も疎な所で決まる。そこで、色に写す前に、どの数も「1 物理画素の面積あたりの点の数」にそろえる。ビンの数は、そのビンの画面の上の面積（セルの幅 ÷ 256 × x の 1 単位の画素 × セルの高さ ÷ 256 × y の 1 単位の画素）で割る。葉の塗りは、葉の点の数を葉のセルの画面の上の面積で割る。選ぶビンは 1〜2 画素四方なので、`Log` の見え方は「選んだ水準のビン 1 つあたり」とほぼ同じになる。画像の命令では、この割り算をタイルごとの引数で行う。上端は、画像の `Paint` が値を変換してから比べるので、変換した後の値で渡す（PR #463 のレビュー）。a をタイルのビンの面積として、`Linear` は上端を m · a に、`Log` は symlog の定数を a にして上端を log10(1 + m) に、`Cbrt` は上端を m^(1/3) · a^(1/3) にする。どれも、c / a を同じ写し方で写したのと同じ値になる。葉の塗りは CPU で色を求める
- **上限で止まった葉**（`CappedLeaf`、`CoincidentLeaf`、§3.4）: その葉の点は、祖先のタイルのビンに数えられているので、密度では特別に扱わない（ヒットテストだけが葉の先頭の点を読む。行 R3c）
- **描き方**（画像の命令、オーナーの決定、2026-11-13、Issue #462 の決定 25）: 密度タイルは、ラスタの画像と同じ `DrawImage`（`ImageInstance`、`Image.hlsl`、§5.1・§5.3）で描く。新しい命令・シェーダ・パイプラインは作らない。1 枚のタイルを 1 つの `ImageInstance` にし、最近傍で読む（補間しない）。ビンの数 c を、`DensityNorm` と濃さの上端 m で t に写す: `Log` は log(1 + c) / log(1 + m)（画像の変換の symlog で、定数 1）、`Linear` は c / m（線形）、`Cbrt` は ∛c / ∛m（pow で、指数 1/3）。下端は 0、上端は m。色は色の表で引く: `DensityMap` が null なら、透明（t = 0）から層の色（`Color` か系列の色。t = 1）までの 256 段の色の表、`DensityMap` があれば、その写像の表。不透明度は `Opacity`。c = 0 のビンは透明にする（画像の記録の印に「0 を透明にする」を 1 ビット足す。層の色の表では t = 0 がもとから透明）。層の色の表は、層の色が変わったときだけ作る（`ColorMap` を 1 つ作る。確保はその時だけ）。色の表のテクスチャ（64 行）が埋まったら、そのフレームで使っていない、最も前に使った行を新しい表に使い回す。層の色を何度も変えても埋まったままにならない。1 つのフレームで 64 を超える表を使うときだけ例外にする（PR #497 のレビュー、Issue #464 の決定 12）
- **祖先のタイル**: その水準のタイルがないセルは、画像の「タイルがまだないとき祖先の一部を読む」引き当て（`SampleOrigin`・`SampleScale`）で、祖先のタイルのそのセルにかかる部分を描く
- **濃さの上端 m**: 密度タイルは、作るときにタイルごとの最大のビンの数を、そのタイルの水準のビンの数のまま持つ（`DensityTiles` の項目に足す。行 C3b の作り方の変更で、タイルのバイト数は変わらない）。Issue #572 から、16 × 16 ビンのブロックごとの最大も持つ（§3.4 の「ブロックの最大」）。そのフレームで描くタイルの、画面の中の部分の最大を、上の正規化をした値（そのタイルのビンの画面の上の面積で割った値）で比べて m とする。画面の中の部分は、描くセルの箱（祖先のタイルから描くセルは、そのタイルの一部）と画面の重なりで、そのビンを、かかるブロックの単位に広げて最大を読む。セルが画面に全部入るタイルは、タイルの最大をそのまま使う。画面の外にはみ出して数えるのは、多くても 16 ビンまでである。Issue #572 までは、画面にかかるタイルの全体の最大を使っていたので、画面の外の濃い塊のタイルが端にかかると、見えている全体の色が薄くなった。粗いスナップショットの m も、粗い密度（水準 8 の 256 × 256）の同じ形のブロックの最大（粗いスナップショットごとに 1 度求める）から、画面の中の部分で読む。葉の塗りも、正規化した数で比べる。層の全部の部分で共通にする（分けた部分の濃さをそろえる）。上端はパネルごとに決める。ファセットのパネルは、それぞれ自分の画面の濃さの範囲を使い切るので、同じ密さでもパネルごとに色が違う（PR #497 のレビュー、Issue #464 の決定 13）。拡大とパンで m は変わる
- **分けた層**: 各部分は自分の索引と密度タイルを持つ。行 R3b1 では、部分ごとの密度を、その部分の色の濃淡で、部分の順に重ねて描いた。行 R3d1 からは、順によらない合成（datashader の平均の色）で描く（下の「行 R3d1 のカテゴリの密度の合成」）
- **索引ができるまで**（Issue #401 の決定 5）: 部分の索引のスナップショットが粗い（`Coarse`）間は、`Draw` によらず、`CoarseDensity`（水準 8 の 256 × 256 の点の数）を、範囲の全体の 1 枚の密度タイルとして暫定で描く（写しの範囲の全体を覆う。ビンは粗い）。その m は、粗い密度の 16 × 16 のブロックの最大（部分の計画が、粗いスナップショットごとに 1 度、65,536 個の数をなめて求める）の、画面にかかるものの最大である（Issue #572）。`Full` になったら、`Draw` に従う。その間のヒットテストは、粗い密度のカーソルの下のビンの点の数を、暫定の印つきで返す（§6.3、行 R3c、Issue #471 の決定 5）
- **`Points` と予算**: `Points` の層で、画面内の点が常駐の予算（256 MB、約 2,200 万点）を超えるときは、予算に入るページだけを描いて暫定の印を立てる（行 R3a と同じ）。密度には戻さない。行 R3b2 から、ページに各ブロックの先頭の割合だけを置いて描き、画面の全体を間引いて見せる。暫定の印は、送り直しが済むまでの間だけ立てる（下の「行 R3b2 の重なりと予算」）
- **クランプする軸**（オーナーの決定、2026-11-13、Issue #464）: 密度は軸のクランプを受けない。画面の中の点だけを描き、画面の中の点だけを数える。画面の外の点を端の列のビンに積むと、端の 1 列に外の全部が集まり、上端 m を支配するためである。生の点で描く同じ層は外の点を端に寄せるので、クランプする軸では、2 つの描き方の絵が端で違う（限界）
  - **生の点の数**（行 R3b3、Issue #712 のオーナーの決定、2026-12-05）: 生の点の道は、クランプする軸では、ビューの外のセルも画面にかかるものとして描き（上の「ページ」、`AxisMap.Sees`）、その点をビューの端に描く。そこで、`Auto` の層の画面内の点の数の上限（`DensityThreshold` と比べる和と、予測時間の $n_v$）は、クランプする軸では、その軸でビューをデータの範囲まで広げた矩形の上限にし、端に描く点を、角の山と辺の山に分けて予測時間に入れる（下の「数え方」「端の山」）。密度と、最大のビン $\rho$ の画面の中の部分（「最大のビン」「密度タイルが付く前」）は、上の決定のまま画面の中の点だけを数える。予算の要るバイトは、記録が描くセルのページから数えるので、今もビューの外のセルのページを含む（変えない）
    - **理由**: 直す前は、上限がビューの中の点だけを数えるので、外の点の多いクランプする軸では、$\hat{T}$ が境目の下でも生の点のフレームが 16.7 ms を超える（下の「計測」）。行 R3b5 の「クロックを追う比」は、その差を GPU のクロックの低さと読んで比を上げ、同じバックエンドのほかの計画の層まで密度に寄せる
    - **数え方**: 部分ごとに、ビューと、クランプする軸ごとにビューの両側にある 2 つの帯を、別々に `Count` に渡す。帯は、クランプする軸ではビューの端からデータの範囲の端まで、もう一方の軸ではビューの幅のままの矩形である（x の帯はビューの左と右、y の帯は下と上）。ビューの端がデータの範囲の外にある側の帯は数えない。ビューは今のまま、セルが 1 物理画素ほどになる水準で数える。帯は、帯の長い 2 辺のそれぞれが切るセルの数が、その辺の向きのビューの物理画素の数を超えない最も深い水準で数え、ビューの水準より深くはしない。数えた値から、次の 4 つを部分ごとに求め、層の全部の部分で足す（下の「端の山」の式が使う）
      - 画面の中の点 $n_\mathrm{in}$: ビューの上限（`Inside + Touching`）。クランプしない層では、今の $n_v$ と同じ値である
      - 辺の山の点 $n_\mathrm{e}$: 帯の上限の和。辺の山は、1 つの軸だけでビューの外にあり、その軸の端に寄せて、辺に沿って描く点である
      - 角の山の点 $n_\mathrm{c}$: 両方の軸がクランプするときだけ、写しの点の数（`SpatialSnapshot.PointCount`）から、ビューの `Inside` と 4 つの帯の `Inside` を引いた値（0 より小さくはしない）。角の山は、両方の軸でビューの外にあり、ビューの 4 つの角の画素に寄せて描く点である。下限を引くので、本当の角の点より少なく出ることはない。1 つの軸だけがクランプするときは 0 である（もう一方の軸でビューの外の点は描かない、`AxisMap.Sees`）
      - 層が描く点 $n_v$（`DensityThreshold` と比べる和と、予測時間の点の項）: 両方の軸がクランプするときは写しの点の数、1 つの軸だけのときは $n_\mathrm{in} + n_\mathrm{e}$（その軸でビューをデータの範囲まで広げた矩形の上限）、クランプしないときは $n_\mathrm{in}$ である
    - **費用**: `Count` が降りるセルは、矩形の周が切るセルの数に比例する（§3.4）。ビューの数え方は今と同じである。帯の長い辺は、多くてもその向きのビューの画素の数のセルを切り、短い辺は、多くてももう一方の向きの画素の数のセルを切る。ビューの幅を $W$、高さを $H$（物理画素）として、1 つの軸だけがクランプするときは、ビューと 2 つの帯で多くて x の帯なら $6W + 4H$ 個（1,920 × 1,080 で約 15,840 個、今のビューの周の 6,000 画素の約 2.6 倍）である。両方の軸がクランプするときは、ビューと 4 つの帯で多くて $8W + 8H$ 個（約 24,000 個、約 4 倍）である。どちらも拡大の深さ（データの範囲とビューの比）によらない。Issue #712 の 2026-12-05 の決定は、両方の軸がクランプするときはセルを降りないとしていた（角と辺を分けないので写しの点の数だけで足りた）。端の山を角と辺に分けたので（下の「端の山」）、帯を数える。帯をビューと同じ水準で数える形は採らない。長い辺が切るセルの数が拡大の深さに比例し、幅をデータの範囲の 1e-4 にした 1,920 px のビューでは 1 辺 1.9e7 個になって、フレームの仕事が拡大とともに増えるからである
    - **帯の水準で増える分**: 帯の水準のセルは、ビューの水準のセルより大きいことがある。帯の長い辺にかかるセルの点は全部 `Touching` に入るので、$n_\mathrm{e}$ は、その辺の外側のセル 1 つ分の幅の点だけ大きく出る。その点は、両方の軸がクランプするときは角の点でもあり、$n_\mathrm{c}$ にも入る（帯の `Inside` は引くが、`Touching` は引かない）。どちらも大きく出るだけで、大きく出た分は密度の側に倒れる。例として、1,920 × 1,080 のビューで x だけがクランプし、データの範囲の中央を x と y の両方で 100 倍に拡大したときは、帯の長さはそれぞれ x の範囲の 0.495 倍なので帯の水準は 11 で、セルの高さはビューの高さの約 0.049 倍（約 53 px）である。$n_\mathrm{e}$ は、帯の点の約 1 割だけ大きく出る
    - **端の山**（Issue #712 の 2026-12-19 の決定、spike の結果からの置き換え）: 端に描く点は、画面の中の点と別の項で予測時間に入れる（上の「予測時間」の式）。角の山の点は 41.17 ms/1e7 点で、印の面積を掛けない。辺の山の点は 0.2107 ms/(1e7 点·px²) に印の面積 $A$ を掛ける。重なりの項 $0.0690\,n\,A\,\rho^{0.37}$ の $n$ は $n_\mathrm{in}$ だけで、端の点には $\rho$ を使わない。$\rho$ は画面の中の点の値で、外の点には合わないためである。点の項 $6.11\,n_v$ は端の点も数える
      - **理由**: 角に積まれた点の GPU 時間は、印の面積によらず点の数に比例した。1.6e7 点で、1 DIP は 75.20 ms、12 DIP は 79.16 ms で、印の面積は 144 倍違う。辺に積まれた点の時間は、印の面積とともに増えた（§9 の「クランプする軸の端の山」）
      - **当てはめ**: 両方の軸をクランプした一様な点の 86 場面（4e6・8e6・1.6e7 点、直径 1〜12 DIP、角の山・左右の辺の山・上下の辺の山・角と辺の両方の山の 2 つの箱）を 3 巡測った。純粋な山の形の 1・2・6・12 DIP の 33 場面で当てはめ、4・8 DIP と箱の 53 場面で確かめた。誤差の RMS は 3.91 ms と 3.19 ms で、境目の下で 16.7 ms（GPU p95）を超える場面は、どちらの組にもなかった。条件と値は §9 にある
      - **限界**: 辺の項は、縦の辺と横の辺の平均の係数である。1 点あたり、縦の辺（描く面の高さ 1,035 px）は横の辺（幅 1,845 px）の 1.76 倍かかり、辺の山が濃くなると点の数より速く増える（12 DIP の左右の辺で、点 4 倍で 6.1 倍）。この 2 つは式に入れていない。1e7 点以下で式がいちばん少なく見積もったのは、8e6 点・8 DIP の角の山（予測 39.33 ms、GPU p95 は 4.80 ms 上）と、8e6 点・8 DIP の左右の辺の山（予測 14.87 ms、p95 は 3.29 ms 上）で、どちらも密度になる。spike で測っていなかった場面（1 つの軸だけのクランプ、1 つの角に寄る山、4e6 点より少ない点、円以外の印）は、実装の計測で確かめた（§9、`docs/benchmarks/r3b3-clamp.md` の「実装の計測」）。生の点で 16.7 ms を超えた場面はなく、円の印の誤差の RMS は 2.47 ms だった。次の 2 つは、この形のまま入れる（オーナーの決定、2026-12-19、Issue #712）。1 つは、式が形によらず円の面積を使うので、円以外の印で大きく見積もることである。8e6 点・4 DIP の `Square` の角の山は、予測 39.52 ms に対し GPU p50 13.40 ms で、`Square` の角の山の GPU p50 ÷ 円の式の予測は、4 DIP で 0.34、12 DIP で 0.74（30.13 ms ÷ 40.58 ms）だった。大きく見積もった分は密度の側に倒れ、要件 P-3 を損なう。もう 1 つは、点がほぼ全部 1 つの角に寄る山で少なく見積もることである。8e6 点・12 DIP で予測 39.99 ms に対し GPU p50 46.62 ms だった。予測は境目より上なので密度になる。形ごとの費用は、行 R3b6（`docs/roadmap.md`）の spike で、より多くの場面と確かめの組で測る。深く拡大したビューでは、辺の山 $n_e$ を大きく見積もる。これも、この形のまま入れる（オーナーの決定、2026-12-20、Issue #712）。帯の幅が索引の葉より細いと、帯の中に丸ごと入るセルがほぼなくなり、帯にかかるだけのセルの点の数（`Touching`）が上限として残るためである。両方の軸をクランプした一様な 1.6e7 点で、幅 1e-4 のビューでは、$n_e$ が 507,958 点と読まれ、本当の値は約 3,200 点だった（PR #823 のレビュー対応の計測）。上限なので、見積もりは大きいほうにだけ外れ、密度に替わるのが早くなる。予測時間の増えは 0.2107 ms/(1e7 点·px²) × $A$ × 504,758 点で、6 DIP で約 0.30 ms、12 DIP で約 1.20 ms である。帯をもっと深い水準で数えれば直るが、拡大するほど `CountView` の費用が増え、「どちらも拡大の深さによらない」が成り立たなくなる
    - **計測**（Issue #712、直す前の形。2026-12-19 19:04〜19:25、ほかのプロセスが 5.14〜11.34 コアを使う機械で）: 参照機（RTX 3060 Ti、ドライバ 610.88）、`HyperPlot.E2E` の NativeAOT Release。製品のコードは `main` の `7aa73b5` のままで、場面はタグ `r3b3-clamp-estimate-measurement`（コミット `920491f`）の `estimate <data> <count> one <file> clamp|free`（`EstimateScene`、`run-r3b3-clamp.ps1`）である。一様な 1.6e7 点と 8e6 点、6 DIP（6 物理画素）の `Auto` の層 1 つを、1,920 × 1,080 で、両方の軸をクランプした回（clamp）としない回（free）を交互に描く。1.6e7 点は 2 巡、8e6 点は 1 巡である。値は、保った表示の 3 回の保ちの、それぞれ終わりの 100 tick のうち、生の点で描いた暫定でないフレームの GPU 時間の中央値である。最も深い表示は、15 回の休み（台本の最も深い表示）の終わりの 100 tick から取った。clamp の回のフレームは、どれも最も近い `nvidia-smi` の標本が P0（1,920〜1,950 MHz）だった。clamp の回は GPU が遅れるので、多くの tick が飛ばされた（`LastFrameSkipped`）。数えたフレームは、表示ごとに見た 300 tick（3 回の保ちの終わりの 100 tick ずつ）のうち 98〜300、最も深い表示で見た 1,500 tick のうち 316〜635 である。どの回も、保ちと休みの間に層は密度に替わらなかった

      | 点 | 表示 | 上限（`LastCount`） | $\hat{T}$（ms） | GPU 時間 clamp（ms） | GPU 時間 free（ms） |
      | --- | --- | --- | --- | --- | --- |
      | 1.6e7 | 0 | 1.20e6 | 2.55 | 51.12・50.62 | 4.96・4.92 |
      | 1.6e7 | 1 | 2.07e6 | 3.38 | 42.63・44.07 | 5.20・5.72 |
      | 1.6e7 | 2 | 4.38e6 | 5.82 | 34.26・35.22 | 6.66・6.59 |
      | 1.6e7 | 3 | 6.41e6 | 8.14 | 28.25・29.29 | 7.65・7.85 |
      | 1.6e7 | 4 | 9.19e6 | 11.58 | 23.89・24.82 | 12.42・12.39 |
      | 1.6e7 | 最も深い | 7,941 | 1.56 | 78.26・79.59 | 0.99・0.99 |
      | 8e6 | 0 | 1.03e6 | 2.43 | 21.84 | 4.54 |
      | 8e6 | 1 | 2.19e6 | 3.58 | 17.46 | 6.12 |
      | 8e6 | 2 | 3.87e6 | 5.42 | 13.11 | 6.10 |
      | 8e6 | 3 | 6.92e6 | 9.09 | 9.78 | 7.93 |
      | 8e6 | 4 | 6.92e6 | 9.09 | 9.71 | 7.86 |
      | 8e6 | 最も深い | 3,954 | 1.56 | 39.77 | 1.08 |

      - clamp の GPU 時間は、$\hat{T}$ の 1.07〜20.0 倍（保った表示）と 25.5〜50.9 倍（最も深い表示）である。$\hat{T}$ はどれも境目の 14.1 ms の下で、16.7 ms を超えたのは 1.6e7 点の全部の表示と、8e6 点の表示 0・1・最も深い表示である
      - free の回は、P0 の標本のフレームで $\hat{T}$ の 0.87〜1.14 倍である。表示 0・1 と最も深い表示は、クロックが低いまま（フレームの標本の中央値 450〜1,365 MHz）描いたので、表示 0・1 は 1.54〜1.94 倍、最も深い表示は 0.63〜0.69 倍だった。軽い表示がクロックを上げないことは、spike #761 の記録と同じである
      - 8e6 点の表示 3・4 は、表示が範囲をほぼ覆い（写しの全部の 8e6 点を記録し、上限は 6.92e6）、ビューの外の点が少ない
      - 最も深い表示（幅 1e-4）では、ほとんどの点が 4 つの角の画素に積まれる。GPU 時間から固定の項 1.56 ms を引くと、1e6 点あたり 4.79〜4.88 ms（1.6e7 点）と 4.78 ms（8e6 点）で、点の数に比例する。画面の中の点の項（1e6 点あたり 0.611 ms）の約 8 倍である
      - 上限に外の点を足し、$\rho$ を画面の中のままにした $\hat{T}$ は、1.6e7 点では $n_v$ が 1.6 なので点の数の上限で密度になる。8e6 点では、表示 0 が 8.33 ms（GPU 21.84 ms）、最も深い表示が 6.42 ms（GPU 39.77 ms）で、境目の下のままである
- **凡例**: 密度で描いている層も、凡例は層の行の見本のまま（§4.6、行 R3a）。数のカラーバーは出さない（ビンの数は拡大で変わるので、数の目盛りに意味がない）
- **ヒットテスト**: 密度で描いている層は、カーソルの下の描いたビンの点の数で答える（行 R3c、§6.3 の「散布の索引の道」）。行 R3b1 の間は答えなかった
- **確保**: 切り替えも、タイルの引き当ても、描画も、定常で確保しない（不変条件 3）。画面にかかるタイルの並びは、計画が持つ配列を使い回す。まだ GPU にない密度の面も場所 −1 の記録にするので、同じビューの記録の数は面が届く前も後も同じである（§8.5 の決まり 2、Issue #711）
- 生の点と密度の中間（1e7〜1e8 点を GPU で毎フレーム集計する）は、計測で必要になったときに compute のパイプラインで足す

**行 R3b2 の重なりと予算**（Issue #472）

行 R3a の生の点の道と、行 R3b1 の切り替えを、次のように変える。値は試作（ブランチ `spike/r3b2-split`）の計測で決めた。計測の条件は下の「試作の計測（行 R3b2）」にまとめ、各項目の数字はそこの掃引の番号で指す。`Auto` の切り替えの式は、試作（Issue #552）の計測で決めた（下の「試作の計測（`Auto` の切り替えの式）」。掃引 6〜8）。`Points` の層の送る単位とパンでの送り直しは、試作（Issue #567）の計測で決めた（下の「`Points` と予算」と「試作の計測（`Points` の割合 f）」。掃引 9）。

- **ブロック**（Issue #472 の 2026-11-14 の決定 D1・O5。$B$ の決め方は、Issue #625 の 2026-12-05 の決定で、部分の数から部分の行の割合に替えた）: ページの中の点をかき混ぜる単位を、ページ（65,536 点）からブロックに変える。部分 $i$ のブロックの点の数 $B_i$ は、その部分の行の割合 $r_i / R$（下の「部分の行」）に 32,768 を掛け、大きいほうの 2 のべきに丸め、512〜32,768 に収めた値である: $B_i = \min(32768,\ \max(512,\ 2^{\lceil \log_2 (32768\, r_i / R) \rceil}))$
  - **整数の形**: 対数は使わず、整数で比べる。$B_i$ は、512 から 2 倍ずつ見て、$B_i \cdot R \ge 32768 \cdot r_i$ となる最初の値で、32,768 で止める。割合がちょうど 2 のべきの逆数なら、その値になり、上には丸めない（割合 1/4 は 32,768 × 1/4 = 8,192 で、8,192）。$r_i$ = 0 の部分（行のない部分）は 512 である。$R$ = 0（パネルのどの部分も行を持たない）なら、どの部分も 512 で、描く点はない。対数の式は $r_i$ = 0 で決まらないので、値はこの整数の形で決める。32,768 は 2^15 なので、行の数が 2^48 未満なら、2 つの積は 2^63 未満で `long` に収まる
  - **値の例**: 1 部分の層は $r_i = R$ なので 32,768 である。同じ行の数の $p$ 部分は割合が $1/p$ で、部分の数で決めていた今までの規則と同じ値になる: $p$ = 2〜3 で 16,384、4〜7 で 8,192、8〜15 で 4,096、16〜31 で 2,048、32〜63 で 1,024、64 で 512（32,768 ÷ 6 = 5,461.3 なので、6 部分は 8,192）。Issue #624 の不ぞろいな 6 部分（1e7 行の 9 割の 9e6 行を持つ部分と、2e5 行ずつの部分 5 つ）では、大きい部分が 32,768 × 0.9 = 29,491.2 から 32,768、小さい部分が 32,768 × 0.02 = 655.36 から 1,024 になる（今までの規則では、どれも 8,192）
  - **割合が 2 のべきの逆数をわずかに超える部分**: 大きいほうへ丸めるので、割合が 1/2^k をわずかに超える部分は、ちょうど 1/2^k の部分の 2 倍のブロックになる。8 部分の層で、行の 12.6 % を持つ部分は 8,192（32,768 × 0.126 = 4,128.8）、12.5 % の部分は 4,096 である。掃引 1（Issue #472 の 2 回目の掃引、JIT、一様な 1e7 点、8 部分の全体表示）では、8,192 の点のパスの GPU 時間の p50 は 10.0〜10.3 ms で、最もよい 4,096 の 9.9 ms より 0.1〜0.4 ms 長かった。製品のビルド（行 R3b3、Issue #730。NativeAOT、6 DIP の一様な 1e7 点）では、12.6 % の部分だけが 8,192 の層は 9.77〜9.84 ms、どれも 4,096 の層は 9.73〜9.95 ms で、同じ巡の差 −0.11〜+0.06 ms は巡の間の幅に入った（§9 の「大きさの不ぞろいな部分」）。丸めの向きは今までの規則と同じである（下の「理由」の、6 部分の 8,192 と 4,096 の比べ）
  - **部分の数**: 部分の数は式に入らない。行 R3d3 までは、1 つの層の索引の道の部分は 64 までで、65 個目の部分は例外になる（`InvalidOperationException`。上の、部分が 64（`MaxIndexedParts`）を超える場合）。64 部分でも、割合が 1/64 以下の部分だけが 512 になり、割合の大きい部分はそれより大きい。部分の上限をなくす行 R3d3 の後も、65 以上の部分の $B_i$ は、同じ式で部分ごとの割合から決まる（割合が 1/64 以下なら 512）
  - $B_i$ は 65,536 を割り切る 2 のべきなので、1 ページは 65,536 ÷ $B_i$ = 2〜128 個のブロックに分かれ、ブロックはページをまたがない。ページの最後のブロックは、残りの点だけを持つ
  - ブロックの中の並びは、行 R3a のページの中の並びと同じ規則である。ブロックの k 番目の点は、写しのそのブロックの (k × 104,729) mod n 番目の点（n はブロックの点の数）である
  - $B_i$ は、部分がページを求めるときに `PointPages` に渡し、ページの鍵（スナップショット、ページの番号、$B_i$）に入れる。`PointPages` は、ページを読んで並べ替えるときにその $B_i$ を使う。ズームやパンでは変えない。部分の行の数は計画を作るときに決まり（列の長さは変わらない。長さの違う列は新しい列で、新しい計画になる）、計画の間 $B_i$ は変わらない。部分の数か行の数が変わると（新しい計画）、新しい $B_i$ のページを求め、古い $B_i$ のページは使われないページとして LRU で消える（Issue #472 の 2026-11-21 の決定、問い 1）
  - 同じ部分の $B_i$ を、記録のブロック（下の「見えるブロックだけを描く」）、ページの鍵、ページが持つ点の数（下の「`Points` と予算」の「ページが持つもの」と、予算が満ちたかの判定）、ヒットテストの「描いた点」（§6.3 の「間引いている `Points` の層」）のすべてが使う。記録と描いた点が別の $B$ を使うと、間引いた `Points` の層のヒットテストが、描いていない点に答えるか、描いた点に答えない。同じ層でも、部分ごとに $B_i$ が違いうる
  - **部分の行** $r_i$ と $R$: $r_i$ は部分 $i$ の行の数（その部分に集めた行。x か y が有限でない行も数える）で、セルの取り分（下の「セルの表」の「上限」）と同じ数である。$R$ は、1 つのパネルに重なる、同じ層の索引の道の部分の $r_i$ の和である。行のない部分も、有限な点が 1 つもない部分も、和に入る。ファセットのほかのパネルの部分は $R$ に入れない（Issue #625 の 3 回目の決定 1、2026-12-05）。層の全部の部分の行を分母にすると、1 部分だけのファセットのパネルでもブロックが小さくなり、行 R3d3 の決定 14 の後（パネルの中の部分はいつも 1 つ）は、256 パネルの層のどのパネルも 512 になる。パネルの行を分母にすると、行 R3d3 の後のブロックはいつも 32,768 である。試作 `r3b3-block-share-spike` は層の全部の部分の行を使ったが、計測の場面にファセットがなく、2 つは同じ値だった。今までの規則は、ファセットのパネルを部分の数に入れなかった（Issue #472 の 2026-11-14 の決定、問い 6）。原因は、ブロックの点が画面に散る広さで、パネルは画面の別の所にあるためである。計測は、1 つのパネルをカテゴリで分けた層のものである（掃引 1〜3・5）。ファセットの場面は、試作（Issue #552）で 1 つ測った。一様な 1e7 点を 6 パネルに分けた層は、パネルを部分の数に入れない形（ブロック 32,768）で GPU p95 が 11.75〜11.94 ms、パネルを数えた場合のブロック 8,192 で 13.44〜13.72 ms で、数えないほうが速い（掃引 6。下の「試作の計測（`Auto` の切り替えの式）」の「ファセット」）。2 部分（ブロック 16,384）と 8 部分（ブロック 4,096）の層も、規則どおりのブロックで測った（同じ節の「部分の数」）
  - **理由**: 分けた層が遅かった原因は、かき混ぜる 1 つの範囲の点が画面のどれだけの広さに散るかだった。描画の呼び出しの数、色の切り替え、定数の書き込み、部分の描く順は原因ではなかった（Issue #472 の「決定 1 の調査の結果」）。一様な 1e7 点を 8 カテゴリに分けた層の全体表示は、行 R3a の形（1 ページの 65,536 点を丸ごとかき混ぜる）で点のパスの GPU 時間の p50 が 15.3〜16.1 ms、ブロックを 4,096 点にすると 9.9 ms だった（掃引 1）。GPU の中の理由は確かめていない
  - 画面に 1e7 点の全体表示では、8 部分は 4,096、64 部分は 512 が 3 巡とも最もよかった（掃引 2）。1 部分は、ブロックが大きいほど速い（4,096 で 13.7〜14.2 ms、32,768 で 10.8〜11.2 ms。掃引 5）。6 部分は、8,192 が 4,096 より 3 巡とも速い（同じ巡の比は、中央の塊で 0.90〜0.93、一様で 0.98〜0.99。掃引 3）。そのため大きいほうへ丸める
  - **部分の数でなく行の割合で決める理由**（Issue #625）: 「部分の数 × ブロック ≒ 32,768」（掃引 1）は、部分がどれも同じ割合の点を持つ場面だけで決めた。1 つのブロックの点が散る広さは、ブロックの点の数 ÷ 部分の点の割合に比例すると読め、同じ大きさの部分ではこれが 32,768 になる。部分の数で決めると、点の 9 割を持つ部分にも 32,768 ÷ 6 から 8,192 がかかり、その部分のブロックが散る広さは、1 部分を 8,192 で描くのとほぼ同じになる。そこで、部分ごとに行の割合から決める。セルの取り分も、同じ行の割合で分けている（下の「セルの表」）
    - 計測（Issue #625 の Result。試作 `r3b3-block-share-spike`、コミット 42cb259、`origin/main` 367cde4 から。NativeAOT、参照機、1,920 × 1,080、1e7 点・直径 6 DIP・不透明度 0.6・σ 10 の塊の全体表示、`Draw` は `Points`。4 つの設定を 1 つの実行ファイルで、A, B, B, A の順に 3 巡、1 設定 6 回、1 回 600 フレーム。ほかのプロセスは 2.9〜15.3 コア、GPU はどの回も P0）

      | 設定 | 場面と各部分のブロック | GPU p50（ms、6 回の範囲。中央の値） |
      | --- | --- | --- |
      | U-rule | 不ぞろいな 6 部分、どれも 8,192（部分の数の規則） | 21.23〜22.22（21.45） |
      | U-share | 同じ層、9e6 行の部分 32,768、2e5 行の部分 1,024（行の割合の規則） | 17.21〜17.87（17.33） |
      | S32 | 同じ点の 1 部分、32,768 | 18.37〜19.10（18.42） |
      | S8 | 同じ点の 1 部分、8,192 に固定 | 22.87〜23.56（23.03） |

    - 同じ巡の比（各巡の同じ設定の 2 回の平均どうし）は、U-share / U-rule が 0.789〜0.813（差は 4.01〜4.65 ms）、S8 / S32 が 1.238〜1.257 だった。不ぞろいな 6 部分の遅さは、点の 9 割を持つ部分のブロックが 8,192 であることで説明できる（1 部分を 8,192 で描く S8 が、U-rule の近くにある）。部分に分けた U-share は、S32 より遅くならなかった
    - **U-share が S32 より短いこと**: U-share は S32 より、中央の値で 1.09 ms（18.42 と 17.33 ms）短く、同じ巡の比は 0.926〜0.951 で、6 回の幅の外にある。散る広さの見方では、U-share の大きい部分は 32,768 ÷ 0.9 ≒ 36,409、小さい部分は 1,024 ÷ 0.02 = 51,200 で、どちらも S32 の 32,768 より広い。向きは合う。大きさを見るため、S8 / S32 の比（広さ 4 倍で 1.238〜1.257）から、時間が広さの −α 乗に比例すると置くと α = 0.154〜0.165 で、点の数で重みづけた U-share / S32 は 0.9 × (1/0.9)^−α + 0.1 × 1.5625^−α = 0.977〜0.979 になる（1.5625 = 51,200 ÷ 32,768）。この式の見積もりでは、U-share は S32 より約 0.4 ms（18.42 ms の 2.1〜2.3 %）短く、測った 1.09 ms より小さい。同じ式は、等しい 6 部分（広さ 49,152、32,768 の 1.5 倍）を 1 部分の 0.935〜0.939 倍と見積もるが、Issue #624 の記録では 0.72〜0.74 倍だった（13.87〜14.00 ms と 18.94〜19.21 ms。別のセッションの値）。この式は、向きは合うが大きさは外れる。そのため、約 0.4 ms は式の見積もりで、1.09 ms のうち原因を確かめた分ではない。測った値と見積もりの差（約 0.7 ms）を、下の計測で分ける
    - 残りを分ける計測（Issue #625 の 3 回目の決定 2、2026-12-05）: 行 R3b3 の実装の PR で、同じセッションに、U-share、S32、U-big（U-share の層から小さい 5 部分の行を除いた、9e6 行の 1 部分。ブロック 32,768）、U-small（小さい 5 部分だけの 1e6 行。ブロック 1,024）を交互に流す（NativeAOT、上と同じ場面と順で 3 巡）。U-big ÷ S32 が点の数の比 0.9 の近くなら、大きい部分の 1 点あたりの時間は S32 と同じで、差は小さい部分にある。0.9 より幅を超えて小さければ、差は大きい部分にある。U-share − U-big と U-small を並べて、部分の時間が和になるかも見る（§9 の「大きさの不ぞろいな部分」）。結果（Issue #730）: U-big ÷ S32 は 0.872〜0.891 で、差は大きい部分（0.17〜0.51 ms）と小さい部分（0.51〜0.89 ms）の両方にあり、小さい部分の分のほうが大きい。U-small は GPU のクロックが P5 に下がり、和は確かめていない
  - **限界**: 8 部分では、最もよいブロックは画面の点の密度とともに大きくなる（画面に 2.5e6 点で 1,024、1e7 点で 4,096、4e7 点で 16,384。掃引 2）。$B$ は点の密度によらず決めるので、利用者がしきい値を上げるか `Points` を指定して 4e7 点を生の点で描くと、8 部分の 4,096 は最もよい 16,384 より 15〜16 %（6.5〜7.2 ms）遅い。既定の `Auto` で生の点が最も重いのは画面に 1e7 点のときなので、そこで最もよい値に合わせた
- **見えるブロックだけを描く**（決定 D2）: 記録のたびに、画面にかかるセル（上の「ページ」。ビューを印の届く幅だけ広げた範囲にかかるセル）の点の範囲を、ブロックの境まで広げる。その範囲のブロックだけを描き、1 ページの中で続くブロックは 1 回の描画にまとめる。ブロックの中の点はかき混ぜてあるので、ブロックより細かくは切らない。`DrawResidentMarkers`（§5.1）の記録は、ページの中の最初の点と点の数を持つ
  - 道は 1 つで、全体表示もこの道で描く。全体が見えているページは、全部のブロックが続くので、1 ページ 1 回の描画になる
  - 1 ページの描画は、多くても続きの数、つまり ⌈(65,536 ÷ $B$) ÷ 2⌉ 回である（$B$ = 512 で 64 回。見えるブロックと見えないブロックが 1 つおきに並ぶとき）
  - **計測**（掃引 2）: 1.6e8 点の中央 1/16 を見る画面（画面の中は約 1.04e7 点、8 部分、ブロック 4,096）で、ページを丸ごと描くと点のパスの GPU 時間の p50 は 21.24〜21.68 ms、見えるブロックだけを描くと 13.76〜14.34 ms だった。描く点は 1 フレーム 26,848,352（画面の中の 2.58 倍）から 16,518,281（1.59 倍）に減り、描画の回数は 409.7 から 465.6 に増えた。見えるブロックでも画面の中の 1.59 倍を描くのは、見えるかどうかをセル（32,768 点まで）で決め、範囲をブロックの境まで広げるためである
  - 全体表示でも、道は 1 つのままでよい（Issue #577、`docs/benchmarks/r3b2-overlap-budget.md`）。NativeAOT のビルドで、1e7 点・8 部分の全体表示を、ページを丸ごと描く形と交互に 6 回ずつ測った。どちらの形も記録は同じで（1 フレーム 160 回の描画、1e7 点）、GPU 時間の p50 は丸ごとが 10.63〜11.15 ms、見えるブロックが 10.70〜11.09 ms、続けて測った 2 回の比は 0.98〜1.01 だった（ほかのプロセスが 0.7〜2.5 コアを使う機械で）
  - 64 部分（ブロック 512）を拡大した画面は、描画が 1 フレームに平均 202.9 回、最大 384 回で、上の続きの数から出る最悪（1e7 点で約 9,800 回）にはならなかった。見えるかどうかをセルで決めるので、1 つの記録は少なくともセル 1 つ分のブロックを含む（この層のセルは 1 部分 16 個、1 つ 9,766 点で、ブロック 19 個分）。CPU 時間と GPU 時間の p95 の和は 10.19〜10.80 ms で、要件 P-4 に入る（同じ記録。縁の外のセルを描いた後の値）
- **`Auto` の切り替え**（Issue #552 の 2026-11-20 の決定）: `Auto` の層は、予測時間の条件、点の数の上限、予算の条件のどれかが成り立てば、密度で描く（戻り方は下の「入れ替わりを抑える」）。予測時間の条件は、行 R3b1 の条件（画面内の点の数が `DensityThreshold` を超えたら密度）に加える。画面内の点の数が `DensityThreshold` を超えたら常に密度で、それ以下のときだけ、予測時間で決める（下の「点の数の上限」）。この行の最初の設計の重なりの条件（「1 つの部分の最大のビン × 印の面積」がしきい値を超えたら密度。Issue #472 の決定 O1）は、予測時間の条件に代わる。予算の条件と 0.8 倍の帯は変えない。`Points` と `Density` の層は、どの条件も見ない。1 つのパネルに重なる `Auto` の層は、予測時間の条件と点の数の上限を、層ごとではなくパネルの和で比べる（下の「重なる層の和」、Issue #563 の 2026-11-27 の決定）。Issue #680 の実装から、予測時間の条件を、パネルの和ではなく、同じキャッシュを使う全部の計画の tick の和で比べる（下の「キャッシュを分け合う計画」の「tick の時間の和」、Issue #661 の 2026-11-28 の決定）。点の数の上限は、パネルの和のままである
  - **予測時間**: 層を生の点で描いたときの GPU のフレーム時間（p50、ms）を、次の式で見積もる。$\hat{T}$ が 14.1 ms 以上なら、密度で描く。1 つのパネルに `Auto` の層が重なるときは、層ごとの $\hat{T}$ ではなく、パネルの和（固定の項は 1 回だけ数える）を 14.1 ms と比べ、$\hat{T}$ の大きい層から密度に替える（下の「重なる層の和」、Issue #563）。Issue #680 の実装から、パネルの和に代えて、同じキャッシュを使う計画の tick の和（固定の項は tick に 1 回だけ数える）を 14.1 ms と比べ、描いている計画の $\hat{T}$ の大きい層から密度に替える（下の「tick の時間の和」）。式の形は、試作の 41 場面の計測から決めた（下の「試作の計測（`Auto` の切り替えの式）」）。係数と境目は、同じ 41 場面を製品の NativeAOT のビルドで測り直して決めた（下の「製品の計測（`Auto` の切り替えの式）」、Issue #624）

    $$\hat{T} = 1.56 + 6.11\,n_v + 0.0690\,n_\mathrm{in}\,A\,\rho^{0.37} + 41.17\,n_\mathrm{c} + 0.2107\,n_\mathrm{e}\,A$$

    | 記号 | 意味 | 製品が読む所 |
    | --- | --- | --- |
    | $n_v$ | 層が描く点の数 ÷ 1e7（Issue #552 の決定の n） | 行 R3b1 の画面内の点の数の上限（`SpatialSnapshot.Count` の `Inside + Touching`）を、層の全部の部分（色や形で分けた部分と、ファセットのパネル）で足した値。クランプする軸では、その軸でビューをデータの範囲まで広げた矩形の上限（行 R3b1 の「クランプする軸」の「生の点の数」の「数え方」） |
    | $n_\mathrm{in}$ | 画面の中の点の数 ÷ 1e7 | ビューの上限を層の全部の部分で足した値。クランプしない層では $n_v$ と同じ（行 R3b1 の「クランプする軸」の「数え方」） |
    | $n_\mathrm{c}$ | 角の山の点の数 ÷ 1e7 | 両方の軸がクランプする層で、ビューの 4 つの角に寄せて描く点の上限（同じ所）。ほかの層では 0 |
    | $n_\mathrm{e}$ | 辺の山の点の数 ÷ 1e7 | クランプする軸の帯の上限の和（同じ所）。クランプしない層では 0 |
    | $A$ | 印の面積（px²） | 層の直径 d（`Size` に倍率 s を掛けた物理画素）の円の面積 π(d/2)²。形によらず、円の面積を使う |
    | $\rho$ | 最も大きい部分の最大のビン（1 物理画素あたりの点の数） | 密度タイルの、画面にかかるブロックの最大（下の「最大のビン」）。タイルが付く前は、常駐のセルからの見積もり（下の「密度タイルが付く前」） |

  - 定数 1.56 は ms、6.11 は ms/1e7 点、0.0690 は、$A$ を px²、$\rho$ を点/px で入れたときの値である。41.17 は ms/1e7 点、0.2107 は ms/(1e7 点·px²) である（Issue #712 の 2026-12-19 の決定。行 R3b1 の「クランプする軸」の「端の山」）。$n_\mathrm{in}$ = 0 か $\rho$ = 0 の層は、3 つ目の項が 0 になる。クランプしない層は、最後の 2 つの項が 0 で、式は行 R3b2 のままである
  - 1 つの層は 1 つの描き方である（行 R3b1 のまま）。$n_v$ は部分の和、$\rho$ は部分の最大で、部分ごとには切り替えない。式は、層ごとに 1 フレームに 1 回、倍精度で計算する。ビンの走査は要らず、確保もしない（不変条件 3）。値は丸めない
    - **ファセットのパネル**（Issue #600 の実装、2026-11-22）: 層の描き方は、ファセットのパネルをまたいで 1 つである。$n_v$ と、`DensityThreshold` と比べる画面内の点の数の上限は、全部のパネルの部分の和、$\rho$ は全部のパネルの部分の最大である。行 R3b1 の間は、和をパネルごとに取り、パネルごとに切り替えていた。濃さの上端 m（「濃さの上端 m」）とブロックの点の数（「ブロック」）は、パネルごとのままである
  - **境目**（Issue #552 の 2026-11-20 の 2 つ目の決定、Issue #624 で測り直した）: 14.1 ms は、製品のビルドで 16.7 ms に入らなかった場面と、巡で合否が分かれた場面がすべて密度になる、安全な側の値である。要件 P-4 の 16.7 ms ではない。式は、16.7 ms に入る場面と入らない場面を 1 本の線では分けられなかった（下の「分かっている限界」）
    - 上の係数（書いた桁）で計算すると、入らなかった場面と分かれた場面の予測の最小は 14.117 ms（4 DIP の濃い塊。直径 4 px、1e7 点、$\rho$ = 226.43、GPU p95 16.91〜17.03 ms）で、その下で生の点のままになる場面の予測の最大は 13.773 ms（4 DIP の σ 7 の塊、GPU p95 16.28〜16.41 ms）である。境目は、14.117 ms を 0.1 ms の桁で切り下げた 14.1 ms にした（試作の境目と同じ値になった）
    - 当てはめの丸める前の係数では、この最小は 14.113 ms で、どちらの係数でも 14.1 ms 以上である
    - 試作（JIT のビルド）の係数では、同じ場面が 14.138 ms で、境目も 14.1 ms だった（下の「試作の計測（`Auto` の切り替えの式）」）。係数と境目の両方を、製品の値に置き換えた（Issue #624）
  - **1e7 点の条件だけでは足りなかった**: 直径によらない「1e7 点まで生の点」は、8 DIP より大きい印では成り立たなかった。一様な点でも、10 DIP は 1e7 点で、12 DIP は 7.5e6 点で 16.7 ms を超える（下の計測の「一様な点」の表）。式では、一様な点は、6 DIP・1e7 点で 12.17 ms（生の点）、8 DIP・1e7 点で 15.67 ms、10 DIP・7.5e6 点で 14.93 ms、10 DIP・1e7 点で 20.17 ms（どれも密度）になる
  - **点の数の上限**（Issue #552 の 2026-11-20 の 2 つ目の決定）: `DensityThreshold`（既定 1e7）は、生の点で描く画面内の点の数の上限として残す。画面内の点の数の上限が `DensityThreshold` を超える画面は、$\hat{T}$ によらず常に密度で描き、それ以下の画面だけを $\hat{T}$ で決める。1 つのパネルに `Auto` の層が重なるときは、層の上限の和を比べ、点の多い層から密度に替える（下の「重なる層の和」、Issue #563）。式は 1e7 点以下の場面だけで当てはめたので、その外では使わない（2e7 点の場面は当てはめに入れていない）。要件 P-3 の「生の点を描くのは画面内が 1e7 点以下のとき」は変えない。既定の値では、試作の 41 場面のどれも $n_v$ が 1 以下なので、生の点か密度かを決めるのは $\hat{T}$ である。この上限が効くのは、$\hat{T}$ が 14.1 ms に届く前に点の数が `DensityThreshold` を超える層である（たとえば 1 DIP の一様な 1e7 点は 7.80 ms で、境目まで 6.30 ms ある）
  - **スナップショットが確定する前**: 索引のスナップショットが粗い（`Coarse`）間は、`Draw` によらず粗い密度を描くので（行 R3b1 の「索引ができるまで」）、$\hat{T}$ は求めない。式を計算するのは、確定の（`Full` の）スナップショットを描く層だけである。確定のスナップショットを走査した部分が 1 つもないフレームは、覚えた描き方のままにする（下の「入れ替わりを抑える」）
  - **最大のビン**（Issue #472 の問い 3、Issue #572 の 2026-11-30 の決定）: $\rho$ は、行 R3b1 が選ぶ水準（上の「水準の選び方」）で描くタイルの、画面の中の部分の最大のビンの数を、1 物理画素の面積あたりにそろえた値の最大である。行 R3b1 の濃さの上端 m と同じ値である（上の「濃さの上端 m」）。画面の中の部分は、16 × 16 ビンのブロックの単位で、タイルが作るときに持つブロックの最大（§3.4）を読む。フレームの仕事は、画面に全部は入らない端のタイルのかかるブロックの数（1,920 × 1,080 で一辺 256 画素のタイルなら、端のタイルは多くて 26 枚、1 枚に多くて 256 個）で、ビンは読まない。Issue #572 までは、画面にかかるタイルの全体の最大を使っていた（下の「水準が替わるところ」の「画面の端」）。層の部分のうち最も大きい値を使い、部分の値の和は使わない。試作は、数え方をこの定義に合わせて測った（`ProbeOverlap`）。行 R3b2 の最初の設計が引いた値のうち、中央の塊の 109.88 点/px と 6 色の塊の 28.65 点/px は同じで、一様な 1e7 点は 15.21 から 9.58 点/px になった（製品の定義は、x と y の両方でビンの幅が 1 物理画素以上の水準を選ぶため）
    - ビンの面積は、データの範囲と画面の比で 2 のべきごとに変わる（試作の場面で 2.03〜7.10 px²）。同じ点でも、範囲の取り方で $\rho$ が動く。拡大で水準が替わると、$\rho$ は 1〜4 倍に飛ぶ（下の「入れ替わりを抑える」の「水準が替わるところ」）
  - **密度タイルが付く前**（PR #554 のレビューを受けた 2026-11-14 の決定）: 密度タイルは、確定のスナップショットの公開の 2.91〜6.34 秒後に付く（§9 の行 R3b1 の結果）。その間、`Auto` の層は生の点で描けるが、タイルごとの最大はまだない。そこで、タイルが付くまでは、索引のセルの点の数から見積もった値を $\rho$ に使う。確定のスナップショットは、公開のときから常駐のセルの表（セルの点の数、角、広がり）を持つ（`SpatialSnapshot.ResidentCells`。密度タイルは、その後に `AttachTiles` で付く）
    - 見積もりは、画面にかかる常駐のセルについての「セルの点の数 ÷ セルの画面の上の面積（物理画素）」の最大である。セルの面積が、行 R3b1 が選ぶ水準のビンの面積より小さいセルは、ビンの面積で割る
    - 選ぶ水準のタイルがある所では、この値は、タイルが付いた後の最大のビンを超えない（下限）。面積がビン以上のセルは、選ぶ水準のビンを集めたものなので、セルの平均は、中のビンの最大を超えない。面積がビンより小さいセルは、1 つのビンに入るので、そのビンの数はセルの点の数以上である
    - 選ぶ水準のタイルがない疎なセル（祖先のタイルで描く所、行 R3b1 の「水準の選び方」）では、祖先のビンが選ぶ水準のビンより広いので、見積もりがタイルの値を上回ることがある。点の少ないセルなので、値は小さい。見積もりの $\rho$ で密度に替えた層が、タイルが付いた後の $\rho$ では $\hat{T}$ が帯の下端を下回って、生の点に戻ることはありうる
    - 見積もりが届かず、タイルが付いてから密度に替わる層もありうる（塊がセルより小さく、セルの平均が薄まるとき）。その層は、タイルが付くまでの数秒、16.7 ms を超えるフレームで描く
    - 見積もりは、記録の前に、部分ごとに 1 度、画面にかかる常駐のセルを走査して求める（Issue #472 の 2026-11-22 の決定。セルの数は上限 131,072 まで。下の「セルの表」）
    - **記録の前の走査**（Issue #600 の実装、2026-11-22）: どの層も記録する前に、プロットの全部のパネルの、索引の道の点の層の部分を 1 つずつ走査する。確定のスナップショットの部分は、`Auto` の層なら画面内の点の数の上限を数え、`Points` でない層なら密度の欠片（選ぶ水準のセルごとの、自分のタイル、祖先のタイル、葉の塗り）とその最大を求め、`Density` でない層なら常駐のセルを 1 度ずつ見る。セルの走査は、ビューを印の届く幅だけ広げた範囲にかかるセル（記録が点を描くセル。「見えるブロックだけを描く」）の番号を覚え、ビューそのものにかかるセルから見積もりを求める。クランプする軸でも、ビューの外のセルは見積もりに入れない（密度は画面の中の点だけを数える。行 R3b1 の「クランプする軸」）。粗いスナップショットの部分は、粗い密度の欠片を 1 つ作るだけである
    - 記録は、覚えた番号のセルの見えるブロックを描き、セルがビューにかかるかを判定し直さない。5 本目の「要るバイト」は同じ番号のセルのページから数える。セルの表も同じ走査で書く（走査が、常駐のセルの全部について、記録の値（下の「セルの表」）を求めて部分の持つ表に書き、生の点を記録するときに、記録がそれをリストに写す。Issue #603）。生の点のフレームでも、欠片と最大と見積もりを求める（$\rho$ を読むため）。走査の時間は §9 の「重なりと予算」にある
    - 見積もりの $\rho$ を入れた $\hat{T}$（Issue #624 で測った。下の「製品の計測（`Auto` の切り替えの式）」）: 44 場面のどれも、見積もりはタイルの最大の 0.26〜0.91 倍で、タイルの最大を超えた場面はない。見積もりでは 4 場面が境目を下回り、タイルが付くまで生の点で描く。そのうち 16.7 ms に入らないのは 4 DIP の濃い塊（`d4-s6.5`。見積もりで 13.90 ms、タイルで 14.12 ms）の 1 場面で、この層は、タイルが付くまでの数秒、16.7 ms を超えるフレームで描く（上の「見積もりが届かず」）。ほかの 3 場面（`d6-s10-p6`、`d8-s30`、`d10-n7.5e6`）は 16.7 ms に入る
  - **分かっている限界**（Issue #552 の 2026-11-20 の決定、Issue #624 で測り直した）
    - 測った 41 場面のうち、16.7 ms に入らない 12 場面と、巡で合否が分かれた 1 場面は、すべて密度になる。入る 28 場面のうち 10 場面も密度になる。当てはめに入れなかった 3 場面も、入らない 2 場面は密度、入る 1 場面は生の点になる（下の「製品の計測（`Auto` の切り替えの式）」）
    - 係数と境目は、RTX 3060 Ti と製品の NativeAOT のビルド（行 R3c2 の後のシェーダー）の値である（Issue #624）
    - **ほかの機械**（PR #568 のレビューを受けた 2026-11-21 の決定）: 係数と境目は、参照機（要件 §5 の機械、GPU は RTX 3060 Ti）の値である。ほかの機械で、$\hat{T}$ が 14.1 ms 未満の層が 16.7 ms に入るかどうかは保証しない。参照機より遅い GPU（内蔵の GPU など）では、$\hat{T}$ が 14.1 ms 未満の層が 16.7 ms を超えうる。その機械の利用者は、層に `Density` を指定するか、`DensityThreshold` を下げる。`DensityThreshold` が抑えるのは点の数だけで、印の大きさと重なりの側の境目は動かせない。NativeAOT で係数を測り直した後（Issue #624）、機械の速さの倍率を公開の値にした（Issue #571 の 2026-11-27 の決定）。読み書きのプロパティ `GpuTimeScale`（double、既定 1.0 = 参照機）で、$\hat{T}$ に掛けてから境目と比べる。置き場は、行 R3b4 から、バックエンドに 1 つの tick の物（`IGpuBackend.Tick.GpuTimeScale`、§8.4）で、WPF の `HyperPlotView` の同じ名前のプロパティは、その値を読み書きする（§4.9・§7.2。Issue #710 の 2026-12-05 の決定。行 R3b2 では `PlotEngine`・`HeadlessRenderer`・`HyperPlotView` に置いていた。名前は Issue #632 の 2026-11-28 の決定。名前は、掛ける相手が GPU 時間の予測で、値が掛け算の倍率であることを示す。`GpuSpeedFactor` は、大きいほど速いと読めて向きが逆なので採らない。作るときだけ渡す形は、アプリが実際のフレーム時間を見て後から合わせられないので採らない。これは行 R3b2 のときの理由で、行 R3b5 からは、利用者の値は機械の速さで、フレームの時間から合わせるものではない。クロックの変化はライブラリが追う（§7.1 の「機械の速さの倍率」、下の「クロックを追う比」、Issue #759 の決定 15））。遅い機械では 2.0 のように上げる。式の係数と境目（14.1 ms）の意味は変えない。倍率は $\hat{T}$ の全部に掛ける: 切り替えの境目、戻りの $\hat{T}$ と $\hat{T}_4$ の条件、層をまたぐパネルの和（Issue #563）と、計画をまたぐ tick の和（Issue #661。バックエンドの倍率を、ほかの計画の値を含む和の全体に掛ける）も、掛けた後の値で比べる。点の数の上限（`DensityThreshold`）と予算の条件には掛けない。行 R3b5 から、これらに掛けるのは、利用者の `GpuTimeScale` に、ライブラリが追う GPU のクロックの比を掛けた積である（下の「クロックを追う比」、Issue #759 の決定 8・9）。正の有限の値でなければ `ArgumentOutOfRangeException`。極端に大きい値（`1e308` など）は検査を通り、掛けた $\hat{T}$ が `+∞` にもなるので、`Auto` の層は時間で判定するたびに密度になり、生の点に戻らない（無限に遅い機械として扱う）。極端に小さい値（非正規化数など）は $\hat{T}$ をほぼ 0 にするので、時間の条件では密度にならず、点の数の上限と予算の条件だけが効く。倍率は描く機械の値で、データや層の値ではないので、層の仕様（`PointLayerSpec`）には置かない。同じ仕様を別の機械で描いても、仕様を書き換えずにすむ。実行中に変えられる。違う値を置くと、次のフレームで記録し直し（行 R3b1 の「差分」の「見た目」と同じく記録だけ。仕様は同じでも記録する）、覚えた描き方を捨てずに、新しい $\hat{T}$ と帯で判定し直す。密度で描いている層は、掛けた後の戻りの条件が成り立てば生の点に戻り、生の点の層は、掛けた後の $\hat{T}$ が境目以上なら密度になる。同じ値は何もしない。計画は、最後の決めに使った値を覚え、次のフレームで今の値と違えば、マウスだけのフレームのために残したプロット（§5.4）は使わずに描き直す（§8.4 の「倍率」）。ここで比べるのは利用者の値だけで、行 R3b5 のクロックを追う比の変化では記録し直さない（Issue #759 の決定 11）。tick の物はエンジンを知らないので、値を置いてもフレームを求めない。WPF のビューで置くと、そのビューのエンジンがフレームを 1 回求める。図では、図の全部のプロットの計画が同じ値を読む。記録と計測の出力（`DensitySwitch.LastTime` と `LastTimeAtFourBins`）は、倍率を掛けた後の値である（PR #631 のレビュー。行 R3b5 からは、クロックを追う比も掛けた後の値。Issue #759 の決定 8）。`HyperPlotView` の値はバックエンドの値で、破棄したビューに置いても何もしない（大きさと仕様と同じ、§7.2）。実装は Issue #632（行 R3b2 の 5 本目の後）
    - **クロックを追う比**（行 R3b5。Issue #759 の決定 4・6〜9・18〜21・23・25・27、オーナー、2026-12-06〜07。設計は Issue #766 と、決定 18〜21 の Issue #777、決定 23・25・27 と値の Issue #787）: 係数と境目は、GPU が P0 の段で描いた参照機の値である。同じ機械でも、GPU が低いクロックの段（P5・P8）にいる間は、生の点のフレームの GPU 時間が $\hat{T}$ を大きく外れる。spike #761（`docs/benchmarks/r3b4-p3-estimate.md`）の 1e9 点の一様な分布の拡大（`LastCount` が 1e6 以上の生の点のフレーム）では、最も近いクロックの標本が P0 だったフレームの GPU 時間 / `LastTime` は最大 1.12 で、暖機を除く 600 tick の回ごとの比の最大は 1.09〜8.28 だった。外れは GPU のクロックの分だけで、低いクロックの間の GPU 時間 × クロックは、P0 の値と 1〜3 % 以内で合った。要件 P-3 は OS が選んだ GPU のクロックのまま判定する（Issue #759 の決定 2）。そこで、ライブラリが、生の点のフレームの「測った GPU 時間 ÷ 見積もり」の比を追い、利用者の `GpuTimeScale` に掛けて使う（決定 4）。$\hat{T}$ に掛ける倍率は、利用者の `GpuTimeScale` と追う比の積になる。比を育て、比を掛けるのは、tick の印を渡す `RenderFrame`（表示のホスト、§8.4）のフレームだけである。印のない `RenderFrame`（入力の台本、ベンチの場面、印を渡さないアプリ）と `HeadlessRenderer`（待つ `Render` を含む）は、同じバックエンドでも比を 1 として扱い、比を取らない（決定 10、Grill の 3 回目、2026-12-06）。そのため、同じ入力から同じ画素が出ること（不変条件 11）は今のまま守られる
      - **比を取るフレーム**（決定 6・10・14）: 比は、印を渡す `RenderFrame` のフレームのうち、生の点を描く層（生の点で描く `Auto` の層、`Points` の層、行 R3e2 の polar の層）か、行 R3e5 の要素を 1 つずつ描く層（§5.5.3 の「塗る画素と記録の時間」）があるフレームだけから取る。フレームの見積もりは、そのフレームに生の点を描く層の、固定の項の外の項（点の項と重なりの項、クランプする軸では端の山の 2 つの項も。下の「端の山」）の和に、固定の項 1.56 ms を足した値である（参照機の ms で、利用者の倍率も追う比も掛けない。ほかの計画の $U_q$ は入れない）。`Auto` の層の項は、下の「tick の時間の和」の $t_i$ と同じ値である。`Points` の層と polar の層の項は、描く段 s で間引いた点の数 s n と最大のビン s ρ を予測時間の式に入れた値で（polar の層は §5.5.2 の「索引の道の polar（行 R3e2）」の「予算と時間の段」の $\hat{T}_s$ の項、ρ は扇の面積で割った値）、段で点を描かない層の項は 0 である。n と ρ は、cartesian の `Points` の層では、`Auto` の層と同じく、ビューの中の点の数の上の値（`SpatialSnapshot.Count`）と、画面にかかるセルの点の数をビンの面積で割った最大のビンの見積もり（タイルを待つ `Auto` の層が使う値）である（Issue #806 の決定 6。`Points` の層の走査にも `Count` が加わる。その時間は §9 の「索引の道の polar の点」で測る）。polar の層では、下の「予算と時間の段」の n（描くセルの点の数の和）と ρ（扇の面積で割った値）である（決定 7）。この 2 つは見積もりにだけ入り、tick の時間の和には入れない（下の「和に入る層」。行 R3e2 で足した、Issue #806 の決定 5）。行 R3e2 までは見積もりに生の点の `Auto` の層だけが入っていたので、`Points` の層を描く計画が 1 つでも入ったいちばん外のフレームからは、その GPU 時間の分だけ比が大きく出ないように比を取らず（Issue #759 の決定 39）、`Points` か polar の層だけのフレームからも比を取らなかった。1 つのいちばん外のフレームに 2 つ以上の計画が入るとき（アプリが 2 つのエンジンを 1 つの `BeginFrame` で包むときなど）は、入った計画の項の和に、固定の項 1.56 ms を 1 回だけ足した値を、そのフレームの見積もりとする（決定 14。図のプロットと同じ）。同じ計画が 1 つのいちばん外のフレームの中で 2 回以上決めたときは、その計画の最後の決めの項だけを数える。決定 14 の和に、同じ計画の項を 2 回足さない（決定 21、Issue #777）。WPF のビューは、ビューごとに外のフレームを開くので、1 つのフレームに入る計画は 1 つで、その GPU 時間には `D3DImage` への写しも入る（§7.2）。比は、そのフレームの測った GPU 時間（いちばん外のフレームの時間、§5.2）を、この見積もりで割った値である。見積もりが下限（4 ms。下の「値」）より小さいフレームからは比を取らない。試す時間の間の、試す層を生の点で描くフレームからも比を取らない（下の「試しに戻す」）。飛ばした tick（§7.1）はフレームを開かず、マウスだけのフレーム（§5.4）は計画が決めをしないので、どちらも見積もりがなく、比を取らない
      - **環**（決定 6・12）: GPU 時間は、フレームを閉じてから何フレームか後に、フレームの順に届く（§5.2）。そこで、印を渡す `RenderFrame` の計画は、決めの終わりにフレームの見積もりを tick の物に置く。バックエンドは、いちばん外のフレームを閉じるときに、そのフレームの番号（`GpuFrameTime.Frame` と同じ番号）と置かれた見積もりを組にして、tick の物の環に入れる。見積もりの置かれていないフレームは環に入れない。タイマーは、読んだ時間を 1 つずつ tick の物に渡す（internal。最新の 1 つだけを持つ `LastFrameTime` では、1 回の読みで届いた古い時間が落ちるため）。tick の物は、届いた時間と同じ番号の組の見積もりで割って比を求め、届いた番号より古い組は捨てる。環の大きさはタイマーの組の数と同じ 128 で、固定の大きさで先に取り、フレームの経路で確保しない（不変条件 3）。時間の届かないフレーム（時計が飛んだフレームと、デバイスの喪失を見たフレーム。§5.2）からは比を取らない。デバイスを失ったときは環を空にし、比は残す
      - **上げ下げ**（決定 7・20・25）: 比は 1 から始まる。フレームの時間が届いて比が求まるたびに、そのフレームの比と、その前に比に入れたフレームの比の小さいほうを、今の値（下の式で戻した値）と比べ、大きければ比をその値にする（下の「2 フレームの小さいほうで上げる」。決定 7 の「すぐその値にする」を決定 25 で直した）。そうでなければ、時間とともに 1 に向かって戻す。戻す式は、前に上げたときの比を $s_0$、上げてからの経過時間を $\tau$（秒）、半分になる時間を $h$（秒）として、次のとおりである（決定 20、Issue #777）

        $$s = \max\left(1,\ s_0 \cdot 2^{-\tau / h}\right)$$

        比そのものを半分にしていくので、比は有限の時間で 1 に届く（$s_0 = 4$ なら $2h$ 秒）。比 − 1 を半分にしていく形（$1 + (s_0 - 1) \cdot 2^{-\tau / h}$）は 1 に近づくだけで届かず、戻りの帯の際にある表示が戻れない。spike #767 の保った表示 4 は、$\hat{T}$ が 11.26 ms で、帯は 0.8 × 14.1 = 11.28 ms なので、比が 11.28 ÷ 11.26 = 1.0018 を下回らないと戻らない。その形では、比 4 から 1.0018 を下回るまでに $h$ の $\log_2 (3 \div 0.0018) = 10.7$ 倍かかる。比そのものを半分にする形なら $h$ の $\log_2 (4 \div 1.0018) = 2.0$ 倍で、同じ $h$ なら約 5 倍の差がある。この差は $h$ によらない。帯の際との差を $\varepsilon$（表示 4 では 1.0018 − 1 = 0.0018）とすると、比 − 1 の形は $h \cdot \log_2 ((s_0 - 1) \div \varepsilon)$ かかり、際に近い表示ほど長く、$\varepsilon$ が 0 に近づくと限りなく長くなる。比そのものの形は、$\varepsilon$ によらず $h \cdot \log_2 s_0$ のうちに 1 に届く（$h$ が 2 s なら、表示 4 は約 21 s と約 4 s で、前者は表示を保つ 300 tick（5 s）のうちに戻れない）。密度で描く間（比を取るフレームがない間）も、同じ式で 1 に向かって戻す。密度の間に比を下げない形は、一度密度に替わった表示が、表示を替えないかぎり戻らないので採らない（決定 18）。時間は、tick の物が持つ `TimeProvider`（既定は `TimeProvider.System`、試験は偽物を置く internal の口）で読む（決定 13、不変条件 8）。比を読むときに、前に上げてからの経過時間で戻した値を求める。タイマーは持たず、比が戻ってもフレームは求めない（利用者の値を置いたときと同じく、次に描くフレームが新しい値で決める）。上げるのは今の値より大きいときだけで、下げるのは 1 で止まる式なので、比は 1 を下回らない。半分になる時間 $h$ は 1 s である（下の「値」）
      - **2 フレームの小さいほうで上げる**（決定 25・27、Issue #787）: 比を上げる値は、続けて比に入れた 2 フレームの比の小さいほうである。1 フレームだけの跳ねでは比を上げない。「続けて」は比に入れたフレームの順で数える。比に入れないフレーム（見積もりが下限より小さいフレーム、試す時間の間のフレーム、生の点を描く層がないフレーム、時間の届かないフレーム）は数えず、間に挟まっても続きを切らない。ただし、2 つのフレームの時間が届いた時刻の間が、組の幅（1.5 s）より長ければ、古いほうを捨てて、比に入れたフレームが 1 つしかない扱いにする（Issue #759 の決定 29。密度で描く長い間をはさんだ、離れた 2 つの跳ねで比を上げないため）。ただし、試す時間が終わった後、最初に比に入れるフレームは組の幅を見ず、直前に比に入れたフレームと組にする（Issue #759 の決定 32、Issue #793）。試しの前に比に入れたフレームと試しの後のフレームの間には、密度に替わってから比が戻りの帯まで下がる時間（$h$ 1 s で比 4 から約 2 s）、次に試すまでの間（1.5〜8 s）、試す時間がはさまり、どれも組の幅を超えうる。組の幅を見ると、試しが外れるたびに、比が上がるまでの遅い生の点のフレーム（P8 で 22〜34 ms）が 1 つ増える。組の幅を見なければ、試しの前の遅いフレームと試しの後の遅いフレームが組になり、外れの後の最初の遅いフレームで比が上がる。上げる値は 2 つの小さいほうなので、試しの後のフレームの比を超えない。試しをはさまない間（点の数の条件で密度に替わった間など）は今までどおり組の幅で見るので、試しの後の最初のフレームを除いて、離れた 2 つの跳ねでは上げない（決定 35）。tick の物は「試しが終わった」印を 1 つ持ち、どれかの層の試す時間が終わったら立て、比にフレームを入れたら下ろす（決定 33）。印を立てるのは、層の試す時間が時刻で尽きたときだけである。試しが途中で切れたとき（試す時間の間に層が密度に替わったとき、仕様が変わって層の状態を捨てたとき、層を除いたとき）は立てない（決定 36）。試す時間は層ごとの `DensitySwitch` が持ち、2 つの層の試しが重なることもあるが、どの試しの間のフレームも比に入らないので、すべての試しが終わった後の最初のフレームに印が残る。組の幅は試す時間と別の値である（決定 31。試す時間は GPU がクロックを上げるまでの時間、組の幅は 2 つの跳ねを組にしてよい時間の幅）。時刻は tick の物の `TimeProvider` で読む。比は tick の物に 1 つなので、2 つのフレームは、同じバックエンドの印を渡す違うエンジンのものでもよい。比に入れたフレームが 1 つしかない間（初めのフレームと、デバイスを失った後。デバイスを失ったときは、環とともに 2 フレームの比も空にし、「試しが終わった」印も下ろす。決定 37）は、比を上げない。tick の物は、直近 2 フレームの比と、それが届いた時刻を、フィールドに持ち、フレームの経路で確保しない（不変条件 3）
        - **理由**: spike #783（`docs/benchmarks/r3b5-clock-band.md`、§9 の「クロックを追う比」）で、最も近いクロックの標本が P0 のまま密度で描いたフレーム 173 のうち 105（2 つの計画）は、P0 のまま 1〜2 フレームだけ GPU 時間が前後の 1.3〜3.7 倍に跳ね、すぐ上げる形の比が上がって時間の条件で密度に替わったものだった（決定 25）
        - **代わりに払うもの**: クロックが本当に下がったとき（P0 から P3・P5・P8）、比が上がるのが 1 フレーム遅れる。spike #784（`docs/benchmarks/r3b5-clock-min-rise.md`）の 1 つの計画では、比が上がるまでに描いた遅い生の点のフレームが、出来事 1 つあたり 1.0（すぐ上げる形、spike #783）から 1.6 に増えた（+0.6。そのフレームの GPU 時間は回ごとの中央値 36.7〜42.5 ms、最大 74.3 ms）。2 つの計画では 0 から 0.8 に増えた（すぐ上げる形では、もう一方のエンジンの遅いフレームが先に比を上げていた）。比に入れたフレームがまだ 1 つしかない間（初めと、デバイスを失った後）は比を上げないので、そこで起きた最初の遅いフレームにも、同じ 1 フレームの遅れがある。それでも、tick の和の p95 は 2 つの計画で 11.04〜13.78 ms、1 つの計画で 5.36〜8.98 ms で、6 回とも 16 ms 以下だった。実装の測り直し（`docs/benchmarks/r3b5-clock-impl.md`）では、遅い生の点のフレームは出来事 1 つあたり 1 つの計画で 1.96、2 つの計画で 0.96 で、tick の和の p95 は 2 つの計画で 13.48〜14.93 ms、1 つの計画で 7.45〜8.34 ms だった。組の幅より長く比に入るフレームがなかった後（下限より小さいフレームだけを描いた間の後など）も、比に入ったフレームが 1 つしかない扱いになるので、同じ遅れがある。この場面の出来事は、どれも下限より小さいフレームだけの休みの直後で、クロックが下がった最初の 2 フレームの時間が届くまで比が上がらなかった。1 つの計画で spike #784 の 1.6 より多いのは、spike #784 の試作に組の幅がなく、休みの前の比が高ければ 1 フレーム早く上がったためである
        - 3 フレームの小さいほう（k = 3）は採らない。遅れが 1 つの計画で 1 出来事あたり 2.4 フレームに増え、P0 の標本で密度を描いたフレームは 161 で、spike #783 の 173 から減ったとは言えなかった（k = 2 は 177。決定 27）
      - **行き来**（決定 7・18）: 生の点と密度の行き来は、今ある戻りの帯（0.8 倍。下の「入れ替わりを抑える」）と、$\rho$ を 4 倍にした戻りの条件（下の「水準が替わるところ」）で抑える。比が上がるときの跳びは、帯の幅（1 ÷ 0.8 = 1.25 倍）より大きくなりうる（spike #761 の回ごとの比の最大は 1.09〜8.28）。帯は、そのような跳びを吸わない。比が上がって密度に替わった層は、比が 1 に向かって下がり、戻りの条件が成り立つと生の点に戻る。そのときもクロックが低いままなら、そのフレームの時間が届いた後に、比がまた上がって密度に替わる。spike #767（`docs/benchmarks/r3b5-clock-scale.md`、§9 の「クロックを追う比」）で、この戻り方だけでは、クロックが低い間に密度に替えた表示が、クロックの上がる機会をなくすと分かった。密度で描く間は GPU の仕事が軽く（1 フレーム 1.3〜2.5 ms）、GPU は P8 のままクロックを上げない。比が戻りの帯まで下がって層が生の点に戻ると、P8 の生の点のフレームが 22〜34 ms かかり、その時間が届くと比が 4〜6 に上がって、また密度に替わる。比を追わない形（spike #767 の `main`）は生の点を描き続けるので、GPU が P0 に上がり、保った表示 2〜4（画面内の点 4.05e6〜8.50e6）を生の点で描いた。比を追う形は、同じ表示を主に密度で描き、P8 のまま密度と生の点を行き来した（spike #767 の問い 3 が No）。そこで、比の下がりで生の点に戻した層は、決まった時間だけ比に入れずに試す（下の「試しに戻す」、決定 18）。画面内の点の数が上限の 0.8 倍と上限の間にある表示（spike #778 の保った表示 4）は、比が 1 に戻っても点の数の帯で戻れなかったので、時間の条件で替わった層は点の数を上限そのものと比べる（下の「密度に替わった理由」、決定 23）
      - **試しに戻す**（決定 18・19、Issue #777）: 印を渡す `RenderFrame` で、密度で描いていた `Auto` の層が戻りの条件で生の点に戻ったら、比の値によらず、その層は試す時間に入る（比が 1 まで下がってから戻ったときも試しにする。試しにしないと、間が延びた後の戻りで外れを数えられず、間の倍の連鎖が切れる）。試す時間の間は、その層を生の点で描くフレームを比に入れない。フレームの GPU 時間は層ごとに分けられないので、同じフレームのほかの層の分も入れない。1 つのいちばん外のフレームに 2 つ以上の計画が入るとき（決定 14）も、どれかの計画に試す層があれば、そのフレームを入れない。計画は、試す層を生の点で描くフレームでは見積もりを tick の物に置かず、バックエンドはそのフレームを環に入れない。その間に GPU のクロックが上がれば、試す時間の後のフレームの比は 1 の近くで、層は生の点のまま続く。上がらなければ、試す時間の後のフレームの時間が届いて比が上がり、層は時間の条件で密度に替わる。この試しは外れで、次に試すまでの間を延ばす。試す時間の間のフレームは、クロックが上がるまで 16 ms を超えうる（Issue #777 の Option 1 の欠点）
        - **外れと当たり**: 外れは、試す時間が終わってから、試す時間と同じ長さのうちに、層が時間の条件（層の $\hat{T}$、パネルの時間の和、tick の時間の和）で密度に替わることである。その長さの間、生の点のまま続いたら当たりとする。試す時間の間に替わったときと、点の数の上限か予算の条件で替わったときは、外れにも当たりにも数えない
        - **次に試すまでの間**: 外れの後、層は次に試すまでの間、戻りの条件が成り立っても密度のままでいる。最初の間は試す時間と同じ長さで、外れが続くたびに倍にし、上限で止める。当たりで、間を最初の長さに戻す。比は、この間も上の式で 1 に向かって戻す。1 回目の試しは待たない（比で密度に替わった層が初めて戻るとき）。仕様が変わって層の状態を捨てるときは、間と、試しの後に外れと当たりを見る間も捨てる。新しい仕様の層には、前の仕様の外れを持ち越さない（Issue #759 の決定 38）
        - **時刻と持ち主**: 試す時間と間は、比を戻す時間と同じく、tick の物の `TimeProvider` で読む（決定 13）。タイマーは持たず、試す時間や間が終わってもフレームは求めない。次に描くフレームが、決めのときに読む。試す時間の終わり、次に試せる時刻、今の間の長さは、層の切り替えの状態（internal の `DensitySwitch`、層ごとに 1 つ）が持つ。比は tick の物に 1 つなので、ある計画が試す間も、ほかの計画の生の点のフレームは比に入る
        - **印のない使い手**: 試すことと間は、印を渡す `RenderFrame` のフレームだけのものである。印のない `RenderFrame` と `HeadlessRenderer` は比を 1 とするので、試す時間に入らず、間も見ない（決定 10、不変条件 11）
      - **値**（決定 27、Issue #787）: 比を取る下限は 4 ms、半分になる時間 $h$ は 1 s、試す時間は 1.5 s、次に試すまでの間の上限は 8 s、比を上げる 2 フレームの組の幅は 1.5 s である（組の幅は Issue #759 の決定 31、Issue #791。値は決定 29 の上限と同じで、試す時間とは別に置く）。spike #778（`docs/benchmarks/r3b5-clock-probe.md`）でいちばん良かった組で、決定 23 を足した spike #783 と、決定 25 を足した spike #784 で、値を変えずに測り直した（§9 の「クロックを追う比」）
        - 試す時間 1.5 s は、生の点を描き始めてから GPU が P8 から P0 に上がるまでの時間（spike #778: p95 792 ms、2 つのビルドの 90 エピソードの最大 859 ms）より長い（決定 19）
        - 間の上限 8 s は、測った場面では効いていない。spike #778 では外れが 1 回の実行で 5 回以下で、絞り込みの待ちは 2 s を超えず、上限 4 s と 8 s は同じ結果だった。spike #783・#784 は、層ごとの続く外れを数えていない。上限が効く場面（クロックが上がらないまま重い表示を保つ）は測っていない
        - 4 つの値は、tick の物の internal の既定値で、試験は internal の口でほかの値を置ける（公開の API は足さない。決定 8）。上げるときに見るフレームの数 2（上の「2 フレームの小さいほうで上げる」）は定数で、置けない
        - spike で比べた安全な側（試さない形、下限 0 ms、$h$ 2 s。決定 7 のままクロックが低い間は保った表示を密度で描く）は、値が決まったので製品には入れない
      - **密度に替わった理由**（決定 23、Issue #787）: `Auto` の層は、生の点から密度に替わったときに、替えた条件を理由として覚える。理由は 2 つで、時間の条件（層の $\hat{T}$、パネルの時間の和、tick の時間の和）で替わった「時間」と、点の数の上限（パネルの点の数の和）か予算の条件で替わった「点の数か予算」である。1 つのフレームで層を替えるのは 1 つの条件である（点の数の和、tick の時間の和、予算の順に見て、替えた層は後の条件の和から外れる。下の「重なる層の和」と「tick の時間の和」の「替える層と順」）。理由は層の切り替えの状態（internal の `DensitySwitch`）が持つ。印のある使い手に限らず、どの使い手の層も覚える（比を 1 とする使い手の層も時間の条件で替わり、上限の 0.8 倍と上限の間の表示で戻れない形は同じである。同じ入力から同じ理由になるので、不変条件 11 は守られる）
        - **戻り**: 「時間」の層は、戻りの点の数の条件を、戻す層を生の点にしたときのパネルの点の数の和が上限（和に残っている層の `DensityThreshold` の最小）を超えないこと、とする。0.8 倍の帯は使わない。「点の数か予算」の層は、今までどおり和が上限の 0.8 倍を下回ることで見る。時間の 2 つの条件（11.28 ms と $\hat{T}_4$）と予算の戻りの条件は、理由によらず今までどおりである（下の「入れ替わりを抑える」）。印のある `RenderFrame` で戻ると、理由によらず試す時間に入る（上の「試しに戻す」）
        - **持つ間**: 理由は、次に密度に替わったときに書き替える。仕様が変わって覚えた描き方を捨てるときは、理由も捨てる。利用者の `GpuTimeScale` を変えたときは、覚えた描き方と同じく残す
        - **理由**: spike #778 の保った表示 4（画面内の点の上の数 8.98e6）は、保ちに入った最初の P8 のフレームで比が上がって時間の条件で密度に替わり、比が 1 に戻っても点の数が帯（0.8 × 1e7 = 8e6）以上なので戻らず、試しも始まらなかった（保ちの終わりの 100 tick の生の点のフレームは、どの組も 0〜22 %）。決定 23 を足した spike #783 では、同じ表示が 2 つの計画で 668/900、1 つの計画で 900/900 のフレームを生の点で描いた
        - **上限の際で行き来しないこと**: 密度に替える点の数の条件は「和が上限を超える」で、「時間」の層が戻る条件は「和が上限を超えない」なので、同じ和で両方は成り立たない。例として、`DensityThreshold` 1e7 で、点の数の和が 9.9e6 の表示の層が時間の条件で密度に替わったとする。比が下がって時間の 2 つの条件が成り立ち、次に試すまでの間の外にあれば、層は生の点に戻って試す時間に入る。和が 1e7 を超えない間は、点の数では密度に替わらない（時間で替わるのは比が上がったときで、それは試しの外れか、クロックが下がったときである）。ビューが揺れて和が 1.01e7 になると、そのフレームに点の数の条件で密度に替わり、理由は「点の数か予算」になるので、和が 8e6 を下回るまで戻らない。そのため、和が上限をまたいで揺れ続けても、生の点と密度は毎フレームは入れ替わらず、入れ替わるのは、時間の条件の後の戻りの 1 回と、点の数で替わる 1 回だけである。spike #783 の拡大の台本は、1 tick でこの幅（8e6〜1e7）を飛び越えたので、この場面は測っていない。§10 の R3b5 の行の試験で押さえる
      - **残る密度（制約）**（決定 27、Issue #787）: 比は、続けて 2 フレーム遅いフレームで上がる。GPU が P0 の段にいても、実際に遅くなったフレームが 2 フレーム以上続けば、層は時間の条件で密度に替わり、試しに戻るまで密度で描く。spike #784 の保った表示 2〜4 の保ちの終わりの 100 フレームでは、`main`（比を追わない形）が生の点で描いた所を、最も近いクロックの標本が P0 のまま密度で描いたフレームが、2 フレームの組で 5,400 のうち 177（3.3 %。1 つの計画 153、2 つの計画 24）残った。そのうち、クロックが上がった後の待ちでない 130 フレーム（6 続き）は、替わる前の比に入れたフレームが 2 フレーム以上続けて遅かった。遅さは 2 つの形だった
        - グラフィックスのクロック（1,920〜1,950 MHz）もメモリのクロック（7,001 MHz）も変わらないまま、GPU 時間が前の約 2 倍（例: 7.8 ms から 15.0 ms）に段で上がり、2〜4 フレーム続いた（5 続き 94 フレーム）。原因は分かっていない（ほかのプロセスの GPU の仕事と推定するが、確かめていない）
        - P 状態の名は P0 のまま、クロックが 930〜1,020 MHz に下がっていた（1 続き 36 フレーム）。これは本当にクロックが下がった遅さで、密度に替わるのは比の目的どおりである
        - どちらも測ったフレームが実際に遅くなったことへの反応で、比はフレームの数では、クロックの下がりと分けられない（k = 3 でも、4 フレーム続いた段で替わった）。そこで、要件 P-3 の判定で、P0 に上がった後の保った表示を生の点で描くか（spike の問い 3）は、「P0 で密度にするのは、遅いフレームが 2 フレーム以上続いたときだけ」と読む（決定 27）。GPU 時間の段の原因は、実装の PR の計測で、分けられれば記録する（決定 27）
      - **置き場所**（決定 8）: 比は、バックエンドの tick の物（`FrameTick`、§8.4 の「倍率」）に 1 つ置き、同じバックエンドの印を渡す `RenderFrame` の計画が読む（印のない使い手は 1 として扱う。上の決定 10）。計画は、決めのときに利用者の値と比の積を読む（決定 11）。利用者の `GpuTimeScale` と比の積は、今 `GpuTimeScale` が効くところに同じく掛ける: 層の $\hat{T}$ と境目の比べ、戻りの $\hat{T}$ と $\hat{T}_4$ の条件、パネルの時間の和（Issue #563）、tick の時間の和（Issue #661）。点の数の上限（`DensityThreshold`）と予算の条件には掛けない。公開の API は足さず、比は internal で、計測のために internal で読める（決定 16）。効き目は `DensitySwitch.LastTime` で見る。`LastTime`・`LastTimeAtFourBins` と `PointBudget.LastTickTime` は、利用者の値と比の両方を掛けた後の値である（決定 16）
      - **記録し直す条件**（決定 11）: 記録し直す条件と、マウスだけのフレームのために残したプロット（§5.4）を捨てる条件は、利用者の `GpuTimeScale` の値だけで見る（上の「ほかの機械」、§8.4 の「倍率」）。比が変わっても記録し直さない。前のリストを描く計画は、決めで描き方が変わったときに、今ある描き方の比べで記録し直す（下の「変わらないプロット」）
      - **利用者の倍率**（決定 9）: 利用者の `GpuTimeScale` は今のまま残し、追う比と掛け合わせる。利用者の値は機械の速さで、追う比は同じ機械の中のクロックの変化であり、別のものである。比を追うのを止めるスイッチは作らない。止めたい利用者は、層に `Points` か `Density` を指定する
      - **採らなかった形**: 既定の `GpuTimeScale` を上げる形（約 3.6）と、アプリに任せる今の形は採らない（`docs/design-decisions.md` の「GPU のクロックの変化: …」の項、Issue #759 の決定 4）。比 − 1 を半分にしていく戻し方（決定 20）と、密度の間に比を下げない形（決定 18）も採らない（同じ項）。比をすぐ上げる形（決定 7 の元の形）、3 フレームの小さいほうで上げる形（k = 3）、時間の条件で替わった層にも点の数の 0.8 倍の帯を使う形も採らない（同じ項、決定 23・25・27）
    - 4 DIP の場面を 0.9〜2.7 ms 低く見積もる（製品のビルド。試作では 0.5〜2.7 ms）。理由は分かっていない
    - 当てはめに入れなかった 3 場面（Issue #624）: 16 DIP の一様な 5e6 点は、予測 18.00 ms・GPU p50 19.16〜19.54 ms で、1.2〜1.5 ms 低く見積もる。12 DIP の塊（σ 5）の 2.5e6 点は、予測 14.00 ms・GPU p50 10.39〜10.67 ms で、3.3〜3.6 ms 高く見積もる（帯の中で、生の点から入れば生の点のまま）。点の 9 割が 1 つの部分にある 6 部分の塊（σ 10、6 DIP）は、どの部分もブロック 8,192 で描いたとき、予測 18.39 ms・GPU p50 22.11〜22.37 ms で、3.7〜4.0 ms 低く見積もった（同じ点を 1 部分で描く `d6-s10` の 18.94〜19.21 ms より長い）。原因は、点の 9 割を持つ部分のブロックが、部分の数から 8,192 になることだった（Issue #625 の Result）。ブロックを部分の行の割合で決める形（上の「ブロック」）に替えると、この層は大きい部分 32,768・小さい部分 1,024 で描き、試作のビルドで GPU p50 17.21〜17.87 ms、p95 17.73〜18.84 ms だった。予測は測った p50 を 0.5〜1.2 ms 上回る（高く見積もる側）。予測の式は変えない（Issue #625 の Grill の 1 回目の Q4、読み方 (a)）。製品のビルド（行 R3b3、Issue #730）では、GPU p50 17.24〜17.56 ms（直す前の `main` は同じ巡で 21.25〜21.78 ms）で、予測は測った p50 を 0.84〜1.15 ms 上回る（§9 の「大きさの不ぞろいな部分」）。どれも合否の側は正しい（入らない 2 場面は密度、入る 1 場面は生の点）
    - 画面の離れた所に置いた等しい部分を、3.4〜3.7 ms 低く見積もる（行 R3b3 の計測、Issue #730。6 か所に離れた塊（σ 5）を塊ごとの 6 部分で描く `far-s5-p6` は、予測 17.53 ms・GPU p50 20.97〜21.21 ms。同じ点を 1 部分で描くと 15.90〜15.99 ms）。部分は等しいので、ブロックは前の規則でも 8,192 で、行 R3b3 の変更で生じたものではない。予測が境目を超えるので、`Auto` はこの層を密度で描く。ブロックが画面に散る広さか、部分ごとの描画の分かは分けていない（Issue #733、行 R3d3。オーナーの決定、2026-12-05）
    - 16 DIP を超える印、2.5e6 点より少ない点、正規分布と一様のほかの分布、不透明度 0.6 のほかの値、円のほかの形は測っていない
  - **予算**（決定 O2、問い 4、PR #554 のレビューを受けた 2026-11-14 の決定）: そのフレームでキャッシュを使う全部のバイトの合計が、常駐の予算（`DefaultBudget`、268,435,456 B）を超えたら、`Auto` の層を密度に切り替える。層ごとには比べない。予算は 1 つの LRU なので（下の「1 つの LRU」）、たとえば 150 MiB ずつ要る 2 つの層は、層ごとに比べるとどちらも生の点のままになり、合わせた 300 MiB が常駐しきれず、暫定の印が消えない
    - **合計**: 密度タイルのバイト、ラスタのタイルのバイト、生の点で描く全部の層（`Auto` と `Points`。同じフレームで同じキャッシュに描く全部のプロットの層）の要るバイトの和である。Issue #656 から、同じキャッシュを使うほかの計画の層は、その計画が今か 1 つ前のフレームに入った最後の値で数える（下の「キャッシュを分け合う計画」）。層の要るバイトは、ページの単位で数える。見えるブロックを 1 つでも持つページの、中身のバイトの和である（常駐の単位がページのため）。予測時間の条件か点の数の上限で密度になった層と、CPU の道の層は、点のページを使わないので数えない
    - 密度タイルとラスタのタイルのバイトは、前のフレームで使った場所のバイトで数える（今のフレームで使うタイルは、層を記録し終えるまで分からないため。最初のフレームは 0）
    - **替える順**: 合計が予算を超えたら、生の点で描いている `Auto` の層を、要るバイトの大きい順に 1 つずつ密度に替え、その層の要るバイトを合計から引く。合計が予算以下になったところで止める。要るバイトが同じ層は、プロットの番号、層の番号の小さい順に替える。Issue #656 から、並びは今描いている計画の層だけを持ち、替えるのもその層だけである（下の「キャッシュを分け合う計画」の「替える層」と「同じ値のときの順」）
    - `Auto` の層を全部替えても合計が予算を超えるときは、`Points` の層を間引く（下の「`Points` と予算」）。密度を持たない索引の道の層（行 R3e2 の polar の層。`Auto` でも生の点で描く）は、替える層に入れず、`Points` の層と同じに扱う（`Counted`。`Auto` と `Density` の polar の層は、予測時間による時間の段も持つ。下の「索引の道の polar（行 R3e2）」の「予算と時間の段」）
    - 層の描き方は、どの層も記録する前に、この順で 1 度決める（層の要るバイトは、セルの表から、ページを求めずに数えられる）
    - **実装**（5 本目、Issue #627）: 走査した層は、そのフレームの予算（1 つのプロットに 1 つ、図に 1 つ）に入る。予算は、どの層も記録する前に、まず予測時間と点の数で描き方を決め（重なる `Auto` の層はパネルの和で比べる。下の「重なる層の和」）、それから合計で決める。図では、そのフレームに記録する全部のプロットを先に走査してから決める（図のプロットは 1 つのキャッシュのフレームで描くため）。タイルのバイトは、前のフレームで使った 2 つの形式の場所の数 × 266,256 B である。Issue #656 の実装から、予算はキャッシュに 1 つで、そのキャッシュを使う 1 つのプロットの計画と図の計画が分け合う（下の「キャッシュを分け合う計画」）
    - **変わらないプロット**（Issue #636 の 2026-11-28 の決定）: 最後に記録したリストがキャッシュの項目（密度タイルとラスタのタイルを読む画像の記録とその色の表の行、点のページを読む常駐の印の記録）を持つ計画と、走査する層（索引の道の点の層。まだ何も描かない層を含む）を持つ計画は、仕様もビューも変わらないフレームでも、その項目を毎フレーム「使った」にし、層を予算の合計に入れる。記録はし直さず、前のリストを描く（下の「時間」）
      - **印の付け直し**: 図のフレームでは、どのプロットも記録する前（走査の段）に、変わらないプロットが、リストの項目に今のフレームで使ったという印を付ける。そのため、ほかのプロットの求めは、それを追い出さない（「1 つの LRU」）。キャッシュは、場所を空けるたび（表の行は別の色の表を入れるたび）に数える通し番号（`Releases`）を持ち、タイルの場所・色の表の行・点のページの場所ごとに、最後に空けたときの番号を持つ。計画は、リストを記録したか印を付けた直後の番号を覚え、それより大きい番号の場所が 1 つでもあるとき（同じフレームの中で、印の後に空いたときを含む。PR #658 のレビュー）（ほかの計画が追い出したとき）と、装置が失われた後は、印を付けずに記録し直す。どの場所も探さず、リストの項目の数だけ数を読む
      - **予算の合計**: 変わらないプロットの点の層は、前のフレームの走査の結果（画面内の点の数の上限、最大のビン、要るバイト、描くセル、密度の欠片）をそのフレームのものとして予算に入る。ビューと仕様とスナップショットが変わらないので、走査し直しても同じ結果になるためである。その層は、そのフレームに走査した層として、パネルの和（下の「重なる層の和」）にも同じパネルの番号で入る。予算かパネルの和がその層に前の記録と違う描き方を選んだら（ほかのプロットの層が増えて合計が予算を超えたとき、パネルの和が 1 フレームに 1 層ずつ戻すときなど）、そのプロットはそのフレームに記録し直す。走査は前の結果を使う
      - **1 つのプロットだけの計画**（Issue #636 の決定の 2 つ目の点）: 1 つのバックエンドのキャッシュを、複数の計画（同じバックエンドの 2 つのレンダラー、同じホストの資源を使う 2 つのビュー）が使うことがある。変わらない計画は、描く前に、リストの項目が記録した後に空いていないかを同じ数で確かめ、空いていたら記録し直す。そのため、ほかの計画のフレームで追い出された場所を描くことはない。空いていなければ、前のリストをそのまま描く。Issue #656 の実装までは、印は付けず（計画どうしのフレームが分かれ、その計画のほかに、そのフレームで求める層がないため）、予算は計画ごとに 1 つで、合計にほかの計画の層は入らない。合わせて予算を超える 2 つの計画は、互いのページを追い出し合い、そのたびに記録し直して読み直すので、暫定の印が消えないことがある。Issue #656 の実装からは、キャッシュのフレームが tick ごとになり、この計画もリストの項目に今の tick の印を付け直して、前の走査の結果で、キャッシュに 1 つの予算に入る（下の「キャッシュを分け合う計画」）
      - キャッシュの項目も走査する層も持たない計画（線や棒だけのプロット、CPU の道の点だけのプロット）は、前のリストをそのまま描く。追い出されて困るものも、予算に入れる層もないからである
      - **時間**（§9 の「変わらないプロットの印の付け直し」、`docs/benchmarks/r3b2-overlap-budget.md`）: 毎フレーム記録し直す形（Issue #636 の決定の (a) の初めの形）は、変わらないプロットの走査と記録を毎フレーム繰り返し、1e9 点の `Auto` のプロット 1 つにつき、走査と記録が 1 フレーム 1.17〜1.86 ms（p50）かかり、フレームの CPU 時間の p50 は 1.40〜2.30 ms から 2.68〜4.17 ms になった。印を付け直す形の仕事は、リストの項目の数と層の数に比例し、データの点の数によらない。直す前の形との差は、回の間の幅（0.1〜0.2 ms）より小さく、分けられなかった
      - 採らなかった形: 印だけを付け直して層を合計に入れない形（Issue #636 の (b)。合計が足りなくなる）と、制限として書く形（(c)。ほかの中身を持つ場所を描く）
    - 行 R3b1 は「`Auto` の層は、予算を超える前に密度に切り替わる」としていたが、拡大した分けた層では成り立たなかった。1.6e8 点の中央 1/16 を 8 部分で見る画面は、画面の中が約 1.04e7 点でも 376 ページ（295,698,432 B、282 MiB）を要り、予算の 256 MiB を超える（試作の d685752、2026-11-14 14:25〜14:37 の掃引。試作の予算は 1 GB、ページを丸ごと描く形）。部分の 1 ページが、1 部分のときの 8 倍の広さに散るためである
  - **入れ替わりを抑える**（Issue #472 の問い 4、Issue #552 の決定）: 0.8 倍の帯は、行 R3b1 のまま、どの条件にも付ける（行 R3b5 から、時間の条件で密度に替わった層の点の数の条件を除く。下の 2 つ目）。密度へは、$\hat{T}$ が 14.1 ms 以上になったフレーム、画面内の点の数の上限が `DensityThreshold` を超えたフレーム、予算の条件で替える層になったフレームに切り替える。生の点へは、次の 3 つがどれも成り立つフレームに戻す。その間は、前のフレームの描き方のままである。1 つのパネルに `Auto` の層が重なるときは、$\hat{T}$・$\hat{T}_4$・画面内の点の数の上限は、戻す層を生の点にしたときのパネルの和で、戻すのは 1 フレームに 1 層である（下の「重なる層の和」の「戻り」、Issue #563）。Issue #680 の実装から、$\hat{T}$ と $\hat{T}_4$ は、戻す層を生の点にしたときの tick の和で見る（下の「tick の時間の和」の「戻り」）
    - $\hat{T}$ が、境目の 0.8 倍（14.1 × 0.8 = 11.28 ms）を下回り、かつ、$\rho$ を 4 倍にして計算した $\hat{T}$（$\hat{T}_4 = 1.56 + 6.11\,n_v + 0.0690\,n_\mathrm{in}\,A\,(4\rho)^{0.37} + 41.17\,n_\mathrm{c} + 0.2107\,n_\mathrm{e}\,A$。3 つ目の項が 4^0.37 = 1.670 倍になる）も 14.1 ms を下回る（下の「水準が替わるところ」）
    - 画面内の点の数の上限が、`DensityThreshold` の 0.8 倍を下回る。行 R3b5 から、時間の条件で密度に替わった層は、0.8 倍ではなく、上限が `DensityThreshold` を超えないことで見る。点の数の上限か予算の条件で替わった層は、0.8 倍のままである（下の「クロックを追う比」の「密度に替わった理由」、Issue #759 の決定 23）
    - 予算の条件は合計で比べる。密度で描いている `Auto` の層は、上の 2 つが成り立っていて、合計にその層の要るバイトを足しても予算の 0.8 倍を下回るときに、生の点に戻す。戻す順は、要るバイトの小さい順で、戻した層の要るバイトを合計に足してから次の層を見る。Issue #680 の実装から、戻すのは描いている計画の 1 フレームに 1 層で、条件がどれも成り立つ層のうち $\hat{T}$ の小さい層である（下の「tick の時間の和」の「戻り」。Issue #661 の 2026-11-28 の「訂正と Decision」の 2）
    - 覚えた描き方のない層（まだ一度も決めていない層。最初のフレームと、仕様が変わって数え直すフレーム）は、どの条件も成り立たなければ生の点で描く。$\hat{T}$ が帯の中（11.28 ms 以上、14.1 ms 未満）にあっても、生の点から始まる
    - どの部分も確定のスナップショットを走査しなかったフレームは、条件を読まず、覚えた描き方のままにする（PR #602 のレビュー、2026-11-22）。まだ一度も決めていない層は生の点のまま、一度密度に決めた層は密度のままで、フルのスナップショットが戻ったフレームから、また上の帯で決める。この製品では、部分は一度持った確定のスナップショットを、新しい確定のものに替えるときと、部分を手放すときにしか捨てないので、決めた後にこのフレームは来ない。来ても描き方が戻らないように、こう決めておく
    - 時間の帯の広さの例: 一様な 1e7 点・6 DIP の層は $\hat{T}$ = 12.17 ms で、帯の中にある。この層は、生の点から入れば生の点のまま、密度から入れば（もっと多い点の画面から拡大してきたとき）$\hat{T}$ が 11.28 ms を下回るまで密度のままである
  - **水準が替わるところ**（PR #568 のレビューを受けた 2026-11-21 の決定）: 拡大の途中で、行 R3b1 が選ぶ水準が 1 つ深くなると、ビンの画面の上の面積が 1/4 になり、$\rho$ が不連続に上がる。上がり方は 1 倍から 4 倍までである。浅い水準で最大だったビンは、深い水準の 4 つのビンに分かれる。4 つのうち最も多いビンは、元の数の 1/4 以上、元の数以下を持つので、1 物理画素あたりでは元の 1〜4 倍になる（一様な点で 1 倍、1 つのビンに固まった塊で 4 倍）。0.8 倍の帯だけでは、この飛びをまたぐ層がある
    - 例（レビューの例を製品の係数で計算し直した。Issue #624）: 5e6 点（$n_v$ = 0.5）で、3 つ目の項が水準の境の手前で 6.665 ms、先で 9.485 ms（1.42 倍）の層は、$\hat{T}$ が 11.28 ms と 14.1 ms になる。帯だけなら、その拡大率の近くでビューが揺れるたびに、深い側で密度に、浅い側で生の点に入れ替わる
    - $\hat{T}_4$ の条件があると、入れ替わらない。浅い側の $\rho$ を $\rho_L$、深い側を $\rho_H$ とすると、$\rho_H \le 4\rho_L$ なので、深い側の $\hat{T}$ は、浅い側の $\hat{T}_4$ 以下である。深い側で密度になった層（$\hat{T} \ge 14.1$）は、浅い側で $\hat{T}_4 \ge 14.1$ なので、浅い側に戻っても密度のままである。上の例では、浅い側の $\hat{T}_4$ は 1.56 + 3.055 + 6.665 × 1.670 = 15.75 ms で、戻らない。逆に、浅い側で生の点に戻った層（$\hat{T}_4 < 14.1$）は、深い側で $\hat{T} < 14.1$ なので、深い側でも生の点のままである
    - 生の点から密度へ替わる側には、何も足さない。$\rho$ が上がって $\hat{T}$ が 14.1 ms 以上になったら、そのフレームに密度に替える
    - タイルに新しい値は足さない。$\hat{T}_4$ は、同じ $\rho$ から計算する。密度タイルが付く前の見積もりの $\rho$ にも、同じ条件を使う（見積もりは、ビンより小さいセルをビンの面積で割るので、同じ所で 4 倍まで飛ぶ）
    - 1 フレームに水準が 2 つ以上替わる速い拡大では、$\rho$ は 4 倍より大きく飛びうる。そのときも係数は 4 のままにする。この条件が抑えるのは、1 つの境の近くでビューが揺れるときの入れ替わりである
    - この条件で、帯の下にあっても戻らない層が出る。製品の計測（Issue #624）の生の点のままの 18 場面のうち、密度から入って生の点に戻るのは 7 場面（`d1-uniform`、`d1-s10-p6`、`d1-s10`、`d6-n5e6-s8.49`、`d10-n5e6`、`d6-n5e6-s7`、`d6-uniform-p8`。$\hat{T}_4$ は 7.88〜13.60 ms）である。帯の下の残りの 1 場面（`d6-n5e6-s6`。$\hat{T}$ は 10.65 ms、$\hat{T}_4$ は 14.69 ms）と、帯の中の 10 場面は、密度から入ると密度のままになる（試作の係数では、戻るのは 6 場面で、`d6-n5e6-s7` も戻らなかった）
      - この 7 場面は、時間の 2 つの条件だけで数えている。点の数の条件（`DensityThreshold` の 0.8 倍を下回る）も合わせると、既定の 1e7 では、画面に 1e7 点を描く 4 場面（`d1-uniform`、`d1-s10-p6`、`d1-s10`、`d6-uniform-p8`）は 1e7 点が 8e6 点を下回らないので密度のままで、戻るのは 5e6 点の 3 場面（`d6-n5e6-s8.49`、`d10-n5e6`、`d6-n5e6-s7`）だけである。コードは 3 つの条件をすべて見る
    - **画面の端**（Issue #572 の 2026-11-30 の決定）: パンで濃いビンが画面の端に出入りするとき、$\rho$ は、そのビンが画面にかかるブロック（16 ビン）に入るところで替わる。画面の外の濃い塊は、そのブロックが画面にかからなければ $\rho$ に入らない。Issue #572 までは $\rho$ を画面にかかるタイルの全体の最大から取っていたので、濃い塊が画面の外（タイル 1 枚まで先）にあっても、そのタイルが画面にかかれば $\rho$ に入り、その端でビューが揺れると、密度と生の点が入れ替わった（行 R3b2 の 7 本目の計測で、画面の外 9.3 % 先の塊のタイルで ρ が 20,041 倍に飛び、揺らした 300 フレームで 31 回替わった。`docs/benchmarks/r3b2-overlap-budget.md` の「7 本目」）。今の形でも、濃いビンが画面の端から 16 ビンの中にあれば $\rho$ に入るので、その帯の中で揺れると替わりうる。帯の幅は 16 ビンである（選ぶ水準のビンは、x と y の浅い方の軸で 1〜2 物理画素、もう一方で 1 物理画素以上）。濃い塊そのものが画面に出入りするときも同じで、そのときの $\rho$ の飛びは水準の境の 4 倍に収まらないので、戻りの $\hat{T}_4$ の条件は抑えず、抑えるのは 0.8 倍の帯だけである。端のタイルの場面の点の塊では、右の端が 79.667 から 80.000 になるフレームで $\rho$ が 12,525.90 倍に飛び、その位置で揺らすと 300 フレームで 31 回替わる（`docs/benchmarks/r3b2-rho-in-view.md`）。画面に入った塊を生の点で描くと $\hat{T}$ が 39.33 ms なので、そこで密度に替わるのは式のとおりである。ほかの候補（端のタイルに戻りの条件を付ける形、画面の中のビンを毎フレーム全部読む形、今のまま限界とする形）は退けた（Issue #572 の Decision）。水準の境の前後の $\hat{T}$ は、行 R3b2 の 7 本目で測った。境での $\rho$ の飛びは 1.54 倍と 1.69 倍で、境で揺らしても描き方は入れ替わらなかった（§9 の「水準の境の前後の予測時間」）
  - **重なる層の和**（Issue #563 の 2026-11-27 の決定）: 1 つのパネルに重なる `Auto` の層は、時間の条件と点の数の上限を、層ごとではなく、パネルの和で比べる。層ごとに比べると、どの層の $\hat{T}$ も 14.1 ms 未満なのに、層を合わせた GPU 時間が 16.7 ms を超えることがある。予算の条件にあった穴（上の「予算」）と同じ形である。層が 1 つのパネルでは、和はその層の値なので、上の条件と変わらない
    - **時間の和**: パネルの和は、固定の項 1.56 ms を 1 回だけ数え、層ごとの固定の項の外の項を足した値である: $\hat{T}_\Sigma = 1.56 + \sum_i (6.11\,n_i + 0.0690\,n_{\mathrm{in},i}\,A_i\,\rho_i^{0.37} + 41.17\,n_{\mathrm{c},i} + 0.2107\,n_{\mathrm{e},i}\,A_i)$。$n_i$・$A_i$・$\rho_i$ は層 i の値で、求め方は上の表のままである（$n_i$ は層の部分の和、$\rho_i$ は層の部分の最大）。層をまたいで点の数を 1 つの式に足し込むことも、層をまたいで $\rho$ の最大を取ることもしない。和が 14.1 ms 以上なら、生の点で描く層を、層の $\hat{T}$ の大きい順に 1 つずつ密度に替え、その層の固定の項の外の項を和から引く。和が 14.1 ms を下回ったところで止める（予算の「替える順」と同じ形）。$\hat{T}$ が同じ層は、層の番号の小さい順に替える
      - Issue #680 の実装から、時間の和をパネルごとには取らず、tick で 1 つ取る: 描いている計画の全部の生の点の `Auto` の層（図なら全部のプロットの層）と、同じキャッシュを使うほかの計画の最後の値を足し、固定の項は tick に 1 回だけ数える（下の「キャッシュを分け合う計画」の「tick の時間の和」）。パネルの和は、描いている計画の層の一部の和なので、tick の和以下である。tick の和が境目を下回れば、どのパネルの和も下回るので、パネルごとの時間の和は見なくてよい。点の数の和（下）は、パネルごとのままである
    - **点の数の和**: `DensityThreshold` と比べる画面内の点の数の上限も、パネルに重なる `Auto` の層の和で比べる。和が上限を超えたら、生の点で描く層を、点の数の多い順に 1 つずつ密度に替え、その層の点の数を和から引く。比べる上限は、和に残っている層の `DensityThreshold` の最小である（層ごとに値が違うときは、安全の側を取る）。点の数の和を先に見て、残った層で時間の和を見る。1 つの層で「点の数が上限を超えたら $\hat{T}$ によらず密度」とする順と同じである。予算の合計は、その後に見る（上の「予算」）
    - **和に入る層**: パネルに描く `Auto` の層のうち、そのフレームに $\hat{T}$ を求める層（確定のスナップショットを走査した層。上の「スナップショットが確定する前」）である。`Points` と `Density` の層、密度を持たない索引の道の層（行 R3e2 の polar の層）、CPU の道の層は入れない。図のほかのプロットの層は、別のパネルに描くので入れない（予算の合計は、図の全部のプロットで取る）。同じキャッシュを使うほかの計画の層も入れない（下の「キャッシュを分け合う計画」の「tick の時間の和」の「点の数」）。Issue #680 の実装から、これは点の数の和だけの決まりで、時間の和（tick の和）には、図のほかのプロットの層も、ほかの計画の最後の値も入る（下の「tick の時間の和」）
    - **ファセットのパネル**: 和はパネルごとに取り、どれかのパネルで密度に選ばれた層は、全部のパネルで密度で描く（層の描き方はパネルをまたいで 1 つ。上の「ファセットのパネル」）。層の $n_i$ と $\rho_i$ は、上のとおり全部のパネルの部分から取る。GPU 時間は全部のパネルを描く 1 フレームの時間で、層の単独の条件もそう数えているためである。ファセットのパネルはどれも同じ層を持つので、和はどのパネルでも同じになる。パネルごとの値（そのパネルの部分だけの $n$ と $\rho$）で和を取ると、フレームの時間を少なく見積もる（6 パネルに 2 層なら、各層の項が約 1/6 になる）。この読み方は、Issue #563 の 2026-11-28 の決定 1 である
    - **戻り**: 密度で描いている `Auto` の層は、その層を生の点に戻したときのパネルの和で、上の「入れ替わりを抑える」の時間と点の数の条件を見る。時間の和が 11.28 ms を下回り、$\rho$ を 4 倍にした時間の和も 14.1 ms を下回り、点の数の和が上限の 0.8 倍を下回るときに戻す（行 R3b5 から、時間の条件で密度に替わった層は、点の数の和が上限を超えないときに戻す。上の「入れ替わりを抑える」の 2 つ目）。4 倍は、和に入る全部の層の $\rho$ に掛ける。水準が替わると、同じ画面の全部の層の $\rho$ が同時に 1〜4 倍に飛ぶので、上の「水準が替わるところ」の議論が和でも成り立つ。戻すのは、1 つのパネルで 1 フレームに 1 層である。密度で描いている層を、層の $\hat{T}$ の小さい順に見て、条件（と予算の戻りの条件）がどれも成り立つ最初の層を戻す。見る順は、密度へ替えるときと同じで、点の数の和、時間の和、予算の戻りの条件（合計にその層の要るバイトを足しても予算の 0.8 倍を下回る。上の「入れ替わりを抑える」）の順である。戻した層は、次のフレームから生の点の側の和に入る
      - Issue #680 の実装から、時間の 2 つの条件を、戻す層を生の点にしたときの tick の和で見る。点の数の条件はパネルの和のまま、予算の戻りの条件は合計のままである。戻すのは、描いている計画の 1 フレームに 1 層で、パネルごとに 1 層ではない（下の「tick の時間の和」の「戻り」）。下の「細部」の、パネルごとに候補を選んで要るバイトの小さい順に戻す段は、Issue #680 の実装で除いた
      - **細部**（Issue #650 の実装で決めた）: 点の数の和で替える層の点の数が同じとき、戻す層の $\hat{T}$ が同じときも、層の番号の小さい順にする。予算の戻りの条件は、そのフレームに戻す前の合計で見る。Issue #680 の実装までは、図のように戻す候補のパネルが 2 つ以上あるときは、パネルごとに上の順で候補を 1 つ選び、候補を要るバイトの小さい順に見て、合計にその層の要るバイトを足しても予算の 0.8 倍を下回る間だけ戻していた。実装からは、描いている計画の 1 フレームに 1 層を、$\hat{T}$ の小さい順に戻す（下の「tick の時間の和」の「戻り」）。ファセットのように 1 つの層が 2 つ以上のパネルにあるときは、その層のどのパネルの和でも条件が成り立つときだけ戻し、戻したら、その層のどのパネルでも、そのフレームに別の層を戻さない。そのフレームに予算が選ばない層（記録の前に予算を通らない層）は、その層だけの値で選ぶ（層が 1 つのパネルの和と同じ）。密度へ替える側は、パネルをプロットとパネルの番号の順に見て、前のパネルで替えた層を、後のパネルの和から外す。パネルの層の集まりが違うと（ある層の部分の索引が、あるパネルでだけまだできていないフレーム）、前のパネルは、後のパネルで替わる層もまだ生の点として数えるので、要るより 1 つ多く層を替えることがある。余計に替えた層は、次のフレームから戻りの条件で 1 層ずつ戻る（PR #654 のレビュー）
    - 機械の速さの倍率（上の「ほかの機械」。行 R3b5 からは、利用者の `GpuTimeScale` とクロックを追う比の積）は、和の全体（固定の項を含む）に掛けてから比べる。予算の合計には掛けない（バイトで比べる。倍率の違うエンジンが 1 つのキャッシュを分け合っても同じ。下の「キャッシュを分け合う計画」）。tick の和（Issue #661）でも、描いている計画のエンジンの倍率を、ほかの計画の値を含む和の全体に掛ける（下の「tick の時間の和」の「倍率」）
    - **実装**（Issue #563 の 2026-11-28 の決定 2）: 行 R3b2 の実装の 5 本目（予算、Issue #627）のマージの後に Issue を立て、6 本目（`Points` の割合）の前に入れる（ロードマップの行 R3b2）。実装は Issue #650 である。パネルは、記録の前の走査が層の部分を走査するときのプロットとパネルの番号で分ける
    - **計測**（Issue #563 の Result、2026-11-28）: NativeAOT の Release ビルド（試作のブランチ `spike/563-two-layers` の 5112197。タグ `r3b2-two-layers-measurement` で残す）で、8e6 点の層を 2 つ重ねて測った（一様と一様、塊と塊、一様と塊。6 DIP、不透明度 0.6、全体表示、RTX 3060 Ti、1,920 × 1,080、3 巡）。和は、測った GPU 時間の p50 と −0.65〜+0.25 ms（測った p50 から和を引いた差。一様と一様で −0.54〜−0.04、塊と塊で −0.27〜+0.25、一様と塊で −0.65〜−0.02 ms）で合い、当てはめの誤差（場面の外の RMS 1.52 ms）に入った。一様の 2 層は、層ごとには 9.86 ms と 9.84 ms で生の点のままになるが、和は 18.15 ms で、測った時間は 17.61〜18.11 ms だった。和で比べると、$\hat{T}$ の大きい層 0 が密度に替わる。塊と塊の和は 27.84 ms（測った時間 27.56〜28.09 ms）、一様と塊の和は 23.04 ms（22.39〜23.02 ms）である。機械は空いていなかった（ほかのプロセスが 15.4〜15.9 コアを使い、プロセッサ全体は 100 %）。GPU 時間は巡ごとに約 0.6 ms の幅でそろい、この数で進めることは、オーナーが 2026-11-28 に決めた。§9 の項目と `docs/benchmarks/` の記録は、和の実装の PR が、計測の場面のコード（同じコミット）と、実装した後の数とともに足す（Issue #563 の 2026-11-28 の決定 3）。実装の後（Issue #650）、一様の 2 層は層 0 が密度に替わり、GPU 時間の p50 は 8.356〜8.463 ms になった（`main` は 17.367〜17.851 ms。§9 の「重なる層の和」）。既定の `DensityThreshold`（1e7）では、2 層の画面内の点の数の和（1.6e7）が上限を超えるので、時間の和より先に点の数の和が層 0 を替える。`DensityThreshold` を 2e7 にすると、時間の和だけで層 0 が替わる（8.386〜8.458 ms）
  - **採らなかった量**: 「1 つの部分の最大のビン × 印の面積」（Q）だけのしきい値は、印の直径と点の数が違うと、同じ値で合否が分かれた。Q が約 2,140〜2,160 で、4 DIP は入り、6 DIP と 8 DIP は入らない。5e6 点は Q が 5,602 でも入り、8 DIP は 1,389 で入らない（掃引 6）。行 R3b1 の Issue #462 の決定 3 の量（画面内の点の数 × 印の面積）は、一様な 1e7 点と中央の塊を分けられない（点の数も印の面積も同じ）
  - **部分に分けると収まる理由**（掃引 6、1 巡だけ）: 印を約 1 画素（1 DIP）にすると、一様・1 部分の塊・6 色の塊の GPU 時間の p50 は 7.06〜7.68 ms でほぼ同じだった。場面の差は、印の画素を塗る分（6 DIP と 1 DIP の差）にあり、一様で 3.59 ms、6 色の塊で 6.56 ms、1 部分の塊で 11.02 ms だった。塗る画素の総数は 3 つとも同じなので、続けて描く印が同じ画素に重なる度合いで時間が変わっている。GPU の中の理由は分かっていない
  - 索引の道の印の大きさは、行 R3d2 までは層で 1 つである。行 R3d2 から、`SizeBy` を持つ層の式の印の面積 $A$ は、描く点の直径の 2 乗の平均から取る（$A = \frac{\pi}{4}\,\overline{d^2} s^2$、$s$ は倍率）。平均は、エンコードの写しを作るパスの中で求める（下の「行 R3d2 のエンコードの列」）。試作 #517 の 48 の場面で、GPU 時間の予測の誤差の 2 乗平均の平方根は、平均で 2.29 ms、大きさの範囲の最大の直径で 4.97 ms だった。最大の直径は、48 の場面のうち 9 つを、要らないのに密度に替えた。そのため、安全の側の最大を取る前の形（Issue #472 の 2026-11-14 の決定、Issue #553 の 2026-11-27 の決定）はやめた（Issue #499 の決定 34）
- **`Points` と予算**（決定 O2、Issue #567 の 2026-11-21 の決定）: `Auto` の層を全部密度に替えても、合計（上の「予算」）が予算を超えるときは、`Points` の層は、見える各ブロックの先頭の割合 f だけを送って描く。ブロックの中はかき混ぜてあるので、先頭の f はブロックの広さの全体から取った点になり、画面の全体を間引いた絵になる。行 R3a と R3b1 の形（Morton の順に先頭のページだけを描き、残りを空ける）はやめる。密度には戻さない（行 R3b1 のまま）。値は試作（Issue #567）の計測によるもので、条件と表は下の「試作の計測（`Points` の割合 f）」にある。実装は、行 R3b2 の実装の 6 本目の PR である
  - **f**（Issue #472 の問い 5、PR #554 のレビューを受けた 2026-11-14 の決定）: f は、残りの予算 ÷ `Points` の層の要るバイトの合計である。残りの予算は、予算から、密度タイルとラスタのタイルのバイトと、生の点で描く `Auto` の層の要るバイトを引いた値である（数え方は上の「予算」と同じ）。要るバイトは、f で間引く前の、見えるブロックを持つページの中身の全部のバイトで数える。f は、同じフレームの `Points` の層のどれにも、見えるどのブロックにも、同じ値を使う。残りの予算が 0 以下なら f は 0 で、`Points` の層は点を描かない
  - **段**: f は、等比の段（1、1/2、1/4、…）に切り下げて使う。求める段は、f 以下で最も大きい段である（入れ替わりを抑える帯は下）。f が 1 以上なら段は 1 で、間引かない
    - 切り下げるので、`Points` の層のページが持つバイトの合計は、残りの予算を超えない。代わりに、段の比が 2 の間は、残りの予算の半分までを使わないことがある（f = 0.99 の画面は、段 1/2 で描く）
    - 段の比は 2、最も小さい段は 1/512 とする。最も小さいブロック（512 点）が、段 1/512 で 1 点を持つ。ブロックの点の数（512〜32,768）も段（1〜1/512）も 2 のべきなので、満ちたブロックの段の点の数 ⌊s × $B_i$⌋ は s × $B_i$ そのもので、切り捨てで減らない。行 R3b3 から部分ごとにブロックの点の数が違っても（上の「ブロック」）、どの部分の満ちたブロックも、ちょうど割合 s の点を描く。ページの最後の短いブロックだけが、切り捨てで s より少ない割合になりうる（今までと同じ）。f が 1/512 を下回る画面は、点を描かない。7 本目の計測（Issue #697）: 4.4e7 点を予算 1,126,400 B（f 0.002133）で描くと、段 1/512 で 672 ページ（1,031,244 B）を持ち、85,937 点を描いた（GPU 時間の p50 1.91 ms）。予算 786,432 B（f 0.001489）では点を描かず、暫定の印も立たない。要件 §5 の最も大きい 1e9 点の全体表示は、要るバイトが 1.2e10 B で f は 0.0224 になり、段は 1/64 である（268,435,456 ÷ 12,000,000,000 = 0.0224）
    - 等間隔の 1/16 刻みの段は採らない。f が 1/16 を下回る画面（上の 1e9 点の全体表示）で、段が 0 になり、何も描けない
    - 段の比と帯の幅は、6 本目の PR（Issue #674）で測り、比 2 と帯 0.8 のままにした（§9 の「`Points` の割合 f」、`docs/benchmarks/r3b2-overlap-budget.md` の「6 本目」）。一様な 4.4e7 点を辺の 0.6 だけデータの外へパンして戻す台本（f は 0.51〜1.14）で、比 2 は帯の中に収まって 600 フレームに 1 バイトも送らず、比 √2 は段 1/2 と 1/√2 を行き来して 866〜927 MiB を送り、405〜425 フレームが暫定だった。辺の 0.8 の深いパン（f は 2.04 まで）では、比 2 の送りは 849〜861 MiB、比 √2 は 929〜945 MiB だった。比 √2 の帯は、上げるのが f が段の 1.77 倍のとき（比 2 は 2.5 倍）で狭い。帯のない形（上げるのは f が上の段以上のとき）は、f が 1/2 の境をまたいで 1 フレームごとに揺れる台本で、600 フレームの半分が暫定になった（帯 0.8 は 0）。最も小さい段（1/512）は 7 本目で測った。段 1/512 の層は 512 点のブロックから 1 点ずつ描き、f が 1/512 を下回る層は点を描かない（`docs/benchmarks/r3b2-overlap-budget.md` の「7 本目」の「最も小さい段」）
  - **ページが持つもの**: 段 s のページは、各ブロックの、並びの先頭から ⌊s × ブロックの点の数⌋ 点だけを、ブロックの順に詰めて持つ。1 ページは、多くても s × 786,432 B である（段 1/2 で 393,216 B）。ページの鍵は変えない（スナップショット、ページの番号、ブロックの点の数）。キャッシュは、場所ごとに、置いてあるページの段を覚える。同じページを、2 つの段で同時には持たない。`Auto` の層のページと、段が 1 の `Points` の層のページは、今までどおり全部の点を持つ（`Auto` の層は間引かず、予算を超えたら密度に替わる）
  - **描く**: ブロックごとに、ページが持つ先頭と、求める段の先頭の、短いほうを描く。持っている段が求める段と同じページは、続くブロックの先頭がバッファの中でも続くので、1 回の描画にまとめる。持っている段のほうが長いページは、ブロックごとに描く。ブロックごとに描画を分けても、描く時間は変わらなかった（下の計測。153 回と 306 回の比 1.00〜1.03）
  - **送り直し**: 求める段が変わったら、ページを同じ場所に置いたまま、新しい段で作り直して送り直す。済むまでは、上のとおり短いほうを描くので、穴は空かない
    - 持っている段が求める段より短いページは、すぐに送り直しを求める
    - 持っている段が求める段より長いページは、そのまま置き、短いほうを描く。キャッシュの空きが 1 フレームの送り（`FrameUpload`、4,194,304 B）より少ないときだけ、求める段で作り直す（試作の形）
    - 送り直しは、新しいページの読みと同じ道を通る（下の「ページの読み出し」）。ワーカーがページを丸ごと読み、求める段の先頭を並べて、ステージングに置く。先頭はブロックの中を素数の歩みで取るので、段によらず、読むのはページの全部である
    - 1 フレームに送る量は、新しいページと送り直しを合わせて、`FrameUpload`（4 MiB）までである。同時に読むバイト（全部の点のページ 10 枚分。下の「同時に読む数とステージング」）も、新しいページと送り直しで分け合う。まだ何も置いていないページの読みを、送り直しより先に求める（何もないブロックは穴になり、短い先頭は薄い絵で済むため）
    - 読んでいる間に求める段が変わった読みは、捨てない。読み終えたページを、読みを求めたときの段のまま送り、短いほうを描く。持っている段が求める段より短ければ、その後で送り直しを求める。この決まりは、まだ何も置いていないページの読みについてのものである。すでにページを置いた場所の送り直しの読みは、読んでいる間に求める段が、持っている段から見て逆の側に変わったら（多くの点への送り直しを読んでいる間に、少ない点が求められた。またはその逆）、送らずに空け、いまの求める段で読みを求め直す。送ると、求められている点を失うか、要らなくなった場所のためにほかのページを追い出すためである（PR #683 のレビュー。Issue #674 の Decision の案）
    - ヘッドレスの `Render` は、送り直しも待つ。画面に要るページが全部、求める段で常駐してから描く
  - **暫定の印**（Issue #567 の 2026-11-21 の 2 つ目の決定。Issue #472 の問い 5 の決定を直す）: 持っている先頭が求める段より短いブロックが 1 つでも見えている間、暫定の印を立てる。見える全部のブロックが求める段の分を描いたら、印を消す。間引いて描いていること（段が 1 より小さいこと）だけでは、印を立てない。印が立っている間、計画はホストに描き直しを頼むので、止まった視野で印が残ると、描き直しが終わらないためである。PR #554 の設計は「全部の点を描いていないので、暫定の印を立てる」としていた。その文は、この形に替える
    - 間引いて描いていることは、読むだけの公開の値で知らせる（2026-11-28 の 6 本目の前の決定）。`PlotEngine` と `HeadlessRenderer` は、最後のフレームで間引いた `Points` の層があるかと、そのフレームで描いた最も小さい段を読ませる（`IsProvisional` と同じ形。間引いていなければ 1。`HeadlessRenderer` の `IsProvisional` は行 R3b4 で足した。下の「ヘッドレス」の「待つ `Render` の印」）。絵は変えず、表示するかはアプリが決める。名前は `PointFraction` で、WPF の `HyperPlotView` にも同じ名前で置き、エンジンの値を読む（行 R3b2 の `GpuTimeScale` とそろえた。オーナーの決定、Issue #674。行 R3b4 から、ビューの `GpuTimeScale` はバックエンドの値を読む。§8.4）。範囲は、その計画（1 つのプロットの計画か、図の計画の全部のプロット）が最後に記録したときに描いた、全部の `Points` の層の段の最小である。f が 1/512 を下回って点を描かない層があれば 0 になる。前のリストを描く計画は、描く段が変わらないので、最後に記録したときの値を残し、マウスだけのフレームも値を変えない。同じキャッシュを分け合うほかの計画の段は、その計画の値で、このエンジンの値に入らない（f はそろうが、段は層ごとに覚えるので、帯の中で違いうる。PR #673 のレビュー）。値は、エンジンとレンダラーを作ってから最初に描くまで 1 で、例外を投げた `Render` は前の値を残す（Issue #674 の実装の決定の細部）暫定の印は今のまま送り直しの途中だけ立ち、落ち着いた後に描き直しを求め続けることはない。退けた形: 絵の上に短い文（「1/8 の点を表示」など）を描く形（絵が変わり、文の形と位置の設計と、消す口が要る）、知らせない形（落ち着いた後は、間引いているかを利用者もアプリも知る手段がない）
  - **ヒットテスト**（Issue #567 の 2026-11-21 の 2 つ目の決定）: 間引いている `Points` の層のヒットテストは、描いている点だけに答える。描いていない点（ブロックの先頭に入らない点）には答えない。§6.3 の「描いたもので答える」と、Issue #569 が決める `X` のモードの形（パネルの中に描いた点だけに答える）にそろえる。行 R3c の今の形は、常駐していない点にも索引から答えるので（「常駐すれば描かれる点なので、画がそろうと答えと一致する」）、間引いている層では、描かれることのない点に答えてしまう。§6.3 の文は、Issue #569 の設計の PR が直す。その PR が merge されるまで、§6.3 は今の文のままである
  - **段の帯と、f が飛ぶ所**: 求める段は、f がその段を下回ったフレームに下げる（合計を予算の中に保つため、待たない）。上げるのは、f の 0.8 倍が 1 つ上の段以上になったフレームである（段 1/2 から 1 へは、f が 1.25 以上、つまり要るバイトが残りの予算の 0.8 倍以下になったとき）。上げるときは、f の 0.8 倍以下で最も大きい段にする（f が一度に何段も上がったときも、帯の幅を残して上げる。Issue #674 の実装の決定の細部）。覚えた段のない層（最初のフレーム）は、f 以下で最も大きい段から始める。段は層ごとに覚え、層の `Draw` が替わると忘れる。帯の比 0.8 は、`Auto` の予算の条件の帯と同じ値を置いたもので、6 本目（Issue #674）で帯のない形と比べて、そのままにした（§9 の「`Points` の割合 f」）

    | f が動く所 | 動きの大きさ | 帯が受けるか |
    | --- | --- | --- |
    | パンと拡大で、見えるブロックを持つページが増減する | 1 ページの 786,432 B ずつ。f が 1 より小さいとき、要るバイトは残りの予算より大きいので、残りの予算が 1 ページの 4 倍より大きければ、1 ページの出入りで f が動くのは 25 % 未満である（残りの予算が予算の全部なら 0.3 %） | 受ける。同じ所でビューが揺れても、段は行き来しない。一方向のパンや拡大で f が帯を越えたら、段は 1 度替わる |
    | 密度タイルとラスタのタイルのバイト（前のフレームで使った場所のバイト） | 新しく送るタイルは 1 フレームに `FrameUpload`（予算の 1.6 %）まで。置いてあるタイルを層がまた使い始めると、その分が 1 フレームで足される（タイル 1 枚は 266,256 B） | 残りの予算に対して 25 % 未満の動きは受ける。それより大きい動きは、段が 1 度替わる。7 本目で、密度で描く `Auto` の層のタイル 4,260,096 B（予算の 1.6 %）が残りの予算を動かしても、`Points` の層の段は 1/2 のままだった（§9 の「分けた層と複数の層」） |
    | `Auto` の層が、生の点と密度の間で替わる | その層の要るバイトの全部が、残りの予算に出入りする。大きさに上限はない | 受けない。`Auto` の切り替えが自分の帯で止まっていれば、段の変化は 1 度で済む。画面の端のタイルで `Auto` の層が入れ替わり続けると（上の「水準が替わるところ」の限界、Issue #572）、`Points` の層の段も行き来し、そのたびに送り直す。Issue #572 の決定（2026-11-30）で、$\rho$ を画面にかかるブロックから取る形にした（PR #703）。濃い塊そのものが画面の端に出入りするところでは、今も入れ替わる（上の「画面の端」） |
    | 段そのもの（比 2） | f が段の境をまたぐと、ページのバイトが 2 倍か半分になる | 受ける（上げる側の 0.8 倍） |

  - **4 本目と 5 本目が前提にすること**（Issue #567 の決定）
    - 4 本目（ワーカーの読み出し）: 読みの求めの段の欄は、段を求める最初の使い手と一緒に 6 本目で足す（Issue #603 の 2026-11-22 のオーナーの決定。6 本目、Issue #674 で足した）。4 本目の段は、いつも 1 である。並べ替えの元は、いつもページの全部（786,432 B）である。送り先は s × 786,432 B 以下なので、20 ページ分の固定のステージング（15,728,640 B、15.0 MiB）は、段によらず上限として足りる
    - 5 本目（予算の合計）: f と `Auto` の予算の条件が使う「要るバイト」は、見えるブロックを持つページの、中身の全部のバイトのままである。キャッシュが実際に使うバイトと、追い出しで空くバイトは、ページが持つ先頭のバイトで数える
  - **計測**（下の「試作の計測（`Points` の割合 f）」。一様な 4.4e7 点、要るバイトは 528,000,000 B（503.5 MiB）で、f は 0.5084）: ページに先頭だけを置く形は、常駐が 251.8〜256.0 MiB で予算に収まった。ページを丸ごと置く形は、常駐が要るバイトと同じ 503.5 MiB（予算の 1.97 倍）になった。丸ごと置いて予算の中に収めると、見える 1,343 ブロックのうち 661（49 %）が描けなかった。描く時間は、2 つの形で変わらなかった。先頭だけを置く形は、f が変わるパンの 1 方向で 308〜371 MiB を送り直し、パンが終わってから 51〜57 フレームで暫定の印が消えた
  - **実装**（6 本目、Issue #674）
    - f と段: 予算（`PointBudget.Decide`）は、戻りの後に f を求め、描いている計画の `Points` の層（`Share.Counted`）の段を、帯で決める（`DensitySwitch.Thin`）。f の分子と分母は、上の「キャッシュを分け合う計画」の「替える層」のとおりで、計画の最後の値は `ResidencyCache.SharingPlan` の `Auto`（生の点の `Auto` の層の要るバイト）と `Points`（`Points` の層の、間引く前の要るバイト）である。生の点の `Auto` の層が残るフレームは、合計が予算以内なので f は 1 以上になり、間引かない。描いている計画に `Points` の層が要るバイトがなければ、f は求めない（無限大と数える）。段は番号で持つ。比 2 では 0 が全部の点、9 が 1/512、10 が点を描かない段である。比 √2 と比べる計測（§9）のために、半分になるまでの段の数（`ResidencyCache.StepsPerHalving`、ふつうは 1、計測だけが 2 にする）を持つ
    - ページ: キャッシュは、場所ごとに、置いてあるページの段と、最後に求められた段を覚える（`PointPages.StepOf`）。`PointPages.Request` は求める段を受け取り、常駐していないページは、その段で読む。常駐しているページの段が違えば、上の「送り直し」の決まりで、読みを求めるか、読み終えた送り直しを同じ場所に送る。送り直しは記録の求めからしか送らないので、新しいページを描くリストは、そのページを送る予定に入れた後に記録したものである。送り直しを待つページ（短いページ、または空きが `FrameUpload` 未満のときの長いページ）があると、前のリストを残す計画も記録し直す（送り直しは記録の求めからしか始まらないため。図の変わらないプロットが長いページを持ったまま前のリストを描き続けると、同じフレームのほかのプロットのページが置けないままになる。Issue #674 の 2026-11-28 のオーナーの決定）。待つヘッドレスの `Render` は、送り直しを待つページがある回も繰り返す
    - 読みの順: 常駐していないページの求めは、読みの場所に空きがなければ、ワーカーがまだ取っていない、多くの点を持つ段へ作り直す送り直しの読みを取り下げて使う（上の「送り直し」の「まだ何も置いていないページの読みを、送り直しより先に求める」）。少ない点を持つ段へ短く作り直す送り直し（空きが `FrameUpload` 未満のときの長いページ）は、常駐していないページの読みより先にする: 空きがなければ、ワーカーがまだ取っていない読みを取り下げ、それもなければ、読み終えてまだ送る予定に入っていない常駐していないページの読みを空けて使う。常駐していないページは、短く作り直した分の空きにしか置けないためである。先にしないと、f が下がるパンの戻りで、置けない新しいページの読みが 10 個の場所を占め、長いページが作り直されないまま残った（Issue #674 の計測。上の文の「送り直しより先に」は、多くの点への送り直しについての決まりと読む。Issue #674 の 2026-11-28 のオーナーの決定）
    - 描く: 記録は、ページごとに、持っている段と求める段の短いほうを描く（上の「描く」）。持っている段が求める段以下の点を持つページは、続くブロックの先頭がバッファの中で続くので 1 回の描画にまとめ、多くの点を持つページは、ブロックごとに描く。持っている段が短いページがあれば、フレームは暫定である
    - 予算が満ちたかの判定（上の「予算が満ちたフレーム」）は、求めるページの、求める段のバイトで見る
    - 1 つの場所を求めるのは 1 つの層の部分だけである: ページの鍵のスナップショットは部分ごとの空間索引のもので、索引は部分ごとに作り（`IndexedPointPlan.Poll` の `BuildSpatialIndex`）、計画どうしでも図のプロットどうしでも分け合わない。部分は 1 フレームにページを 1 度、層の段で求めるので、場所が覚える「最後に求められた段」は 1 つの層のもので、2 つの計画が違う段で同じ場所を作り直し合うことはない（PR #683 のレビュー）
    - 6 本目の限界と、その直し（Issue #674 の計測、Issue #682）: 6 本目までは、読みの場所をページの数で 10 個と数えた。全部の点のページで 2 フレームの `FrameUpload` を満たす数である。段 s のページは s × 786,432 B なので、段 1/2 では 10 個で 1 フレームの枠しか満たさず、読みを求めてから送るまでの 2 フレームの間に、枠の半分しか使えなかった。f が下がるパンの戻り（約 290 MiB を送る）は、1 フレームおきに 3,932,160 B を送り、105 フレームの中で暫定の印が消えなかった（試作の 1/16 刻みは 51〜57 フレーム）。要件 §5 の 1e9 点の全体表示（段 1/64、1 ページ 12,288 B、見える 15,259 ページ）では、1 フレームに 5 ページ（61,440 B）しか送れない。Issue #682 で、同時に読む量をページの数ではなくバイトで数える形にした（下の「同時に読む数とステージング」。ステージングの 15.0 MiB は同じ。Issue #674 の 2026-11-28 のオーナーの決定、Issue #682 の 2026-11-29 の決定）
Grill の前に読んだ行で、Issue #472 の「O2 の前に読んだ事実」に書いた。2016 年の修士論文は読んでいない）: Potree の点の予算は点の数で数え（`src/Potree.js` 101 行、既定 100 万点）、節点を画面で占める大きさの順に取り、予算に入らない節点が出たら走査を終える（`src/Potree_update_visibility.js` 282〜284 行）。根に近い粗い層がいつも画面の全体を覆うので、予算に当たっても空いた所は出ず、粗い所が出る。同じなのは、画面の全体を間引いた絵を出すことである。違うのは 2 つで、Potree は層で間引いて画面で大きく見える所ほど深く読むが、f はどこでも同じ割合で間引く。Potree の予算は点の数で、`ResidencyCache` の予算はバイトである
- **1 つの LRU**（Issue #472 の 2026-11-13 の決定 2）: 予算（256 MiB）は、点のページ・密度タイル・ラスタのタイルで 1 つとして使う。場所が要るときは、今のフレームで使っていないものを、種類によらず古い順に追い出す。今のフレームはキャッシュのフレームで、Issue #656 から tick である。同じ tick に描いたどの計画が使ったものも追い出さない（下の「キャッシュを分け合う計画」）。行 R3b1 までのコードは、点のページの求めで点のページだけを追い出していた
  - **実装**（5 本目、Issue #627）: 追い出すのは、2 つの形式（`float32` と RGBA）のタイルの場所と点のページのうち、最後に使ったフレームが最も古いものである。今のフレームで使ったものは追い出さない。タイルの場所は 64 枚ずつのテクスチャの配列に置き、配列を 1 つ足すのは、予算に 64 枚分の余りがあるときだけである（行 G9 のまま）。そのため、予算にタイル 1 枚分の余りがあっても、その形式の配列に空きがなく、配列も足せないときは、まずその形式の、今のフレームで使っていないタイルのうち最も古いものを追い出して、その場所を使う（点のページを追い出しても、配列に空きはできないため。PR #638 のレビュー）。その形式にそれがなければ、種類によらず最も古いものを追い出す（配列を足せるだけの余りができうるため）。どちらもなければ、そのタイルは −1 で、フレームは満ちたとしない（予算にはタイルのバイトの余りがあるため）
- **ページの読み出し**（決定 O3）: 写しは、いつもワーカーが読む。ワーカーが `ReadBlock` で読み、ブロックごとに並べ替えて、ステージングに置く。フレームのスレッドは、できたページを 1 フレーム 4 MB（`FrameUpload`）まで送るだけで、写しを読まない。そのため、ページが描かれるのは、求めたフレームの次のフレームからである。道は 1 つで、メモリの上の写しも同じ道で読む
  - **理由**（掃引 4。1e9 点、写しは 12.00 GB の一時ファイル、読みはフレームのスレッド）: ページキャッシュにない写しでは、1 ページ（786,432 B）の読みが 2.46〜17.70 ms かかり、フレームの CPU 時間の p95 は 3 回とも 16.7 ms を超えた（止まった視野で 22.9〜166.0 ms、パンで 24.4〜232.6 ms）。超える分は読みで、読みを引いた残りは p50 で約 4〜6 ms だった。ページキャッシュにある写しでは、1 ページ 0.42〜0.57 ms で、フレームの CPU 時間は最大 10.0〜12.2 ms に収まった。1 ページの読みが 17.70 ms の回があるので、フレームの中で時間を見て打ち切る形では、1 ページ分の待ちを止められない。メモリマップの写しは OS がいつでも追い出せるので、ページキャッシュにあるかどうかを、フレームの前に知る方法がない
  - 3 回のうち 1 回だけ読みが 6〜7 倍遅かった理由は分かっていない（ディスクをほかのプロセスがどれだけ使っていたかは、記録していない）
  - ページが埋まるまでの時間は短くならない（193 ページで、ページキャッシュにない読みだけで 0.5〜3.4 秒）
  - **結果**（Issue #603、`docs/benchmarks/r3b2-overlap-budget.md` の「4 本目」）: ワーカーが読む形を、1e9 点の一様（写しは 12.00 GB の一時ファイル）の 10 分の 1 の正方形の視野で、写しがページキャッシュにある回とない回を 3 回ずつ測った（NativeAOT、ほかのプロセスが 4.7〜14.4 コアを使う機械で）。ない回は、場面のスレッドで読んだ 1 ページの p50 が 3.20〜3.36 ms で、ある回との比が 2.61〜4.28 なので数える。ない回のフレームの CPU 時間の p95 は、ページを埋める間 3.89〜4.70 ms、パンの間 3.76〜5.14 ms、最大 6.59 ms で、16.7 ms を超えたフレームはなかった（試作のフレームのスレッドの読みでは、p95 が 22.9〜232.6 ms）。196〜197 ページを埋めるのは、ある回もない回も 41 フレーム（0.68 秒）で、1 フレームの送りの上限（全部の点のページで 5 ページ）で決まる。ワーカーが読んでいるフレームの M4 の抽出（16 本の 1e9 点の系列）は、読みのないフレームと同じ大きさだった（p50 6.1〜7.9 ms と 7.0〜7.9 ms）
  - 今のコード（`origin/main` の 5cf72ae）に、ワーカーが読んでキャッシュに渡す道はない。密度タイルとラスタのタイルは、フレームのスレッドがメモリの上の構造からステージングへ写す（`ResidencyCache.Request`・`RequestDensity`）。ワーカーが関わるのは、ラスタのミップマップの更新だけである。ページの読み出しが、最初の道になる。下の項目は Issue #472 の 2026-11-14 の決定（問い 7）である
  - **プール**（7-1）: 読むのは、スナップショットの索引のプール（その索引を作ったプール）のワーカーである。キャッシュ（`ResidencyCache`）が、読み出しの専用の仕事（`PoolWork`）を、プールごとに 1 度だけ登録する。仕事の登録は配列を作り直すので、ページやフレームごとには登録しない（不変条件 3）。ワーカーが仕事を選ぶ順（§8.1）では「要求された仕事」に入り、フレームの M4 の後、構築の残りの仕事の前に取られる。利用者が渡した本数の少ないプール（要件 N-12）は、読みに使う CPU も抑える。登録した仕事は、キャッシュを捨てるときに外す。キャッシュを作った持ち主（バックエンド、自分のキャッシュを作った計画と図）が、破棄のときにキャッシュを切り離し（internal の口）、キャッシュはプールごとに仕事の登録を外す（`PlotWorkerPool.Unregister`。Issue #603 の 2026-11-22 のオーナーの決定）。切り離しは読みを待たない。処理中の読みは、もう送られないステージングに読み終える。切り離したキャッシュは、読みを求めない。`ResidencyCache` の公開の面は変えない
  - **同時に読む数とステージング**（7-2・7-3。Issue #682 の 2026-11-29 の決定でバイトで数える形にした）: 求めたが始まっていない読み、読んでいる読み、読み終えてまだ送っていないページの送り先を合わせて、全部の点のページ 10 枚分（10 × 786,432 B = 7,864,320 B、2 フレームの `FrameUpload` 分）までにする。全部の点のページなら 10 ページ、段 1/2 のページなら 20 ページ、段 1/64 のページなら 640 ページである。数は固定で、キャッシュに 1 組である。同じキャッシュに描く全部のプロットと層が、プールが違っても合わせて分け合う。段が変わったページの送り直しも、同じバイトを使う
    - **読みの記録**: 読み 1 つは記録 1 つで、記録は求めたスナップショットを覚え、各プールの読みの仕事は、自分のプールの索引のスナップショットの記録だけを取る。記録は、最も小さい段 1/512 のページ（128 点、1,536 B）で 10 ページ分を満たせる 10 × 512 = 5,120 個で、キャッシュが最初にページを求められたときに、ステージングと一緒に 1 度作る。読みは、ページの鍵からの辞書（容量を先に 5,120 取るので、出し入れで確保しない）で引く。求めた記録を数え、ワーカーの読みの仕事は、その数が 0 なら記録をなめずに戻る（ワーカーは仕事を探すたびに読みの仕事を見るため）。空いた記録は、番号の小さいものから使い、記録をなめるのは、最後に使っている記録までにする（フレームの初めの取り下げ、ワーカーの読みの仕事、ヘッドレスの待ち）。読みが 1 つもないフレームは、記録をなめない。5,120 個を毎フレームなめる形は、読みのない止まったフレームで `BeginFrame` に p50 42.5〜53.2 µs かかった（Issue #682 の計測）
    - **並べ替えの元**: 読みは、写しのページの全部を、並べ替えの元に読んでから、段の先頭を送り先へ並べる。元はいつもページの全部（786,432 B）で、共有の 10 枚を持つ。ワーカーは、自分のプールの「求めた」読みを見つけてから空いた元を 1 枚取り、「読んでいる」へ移して読み、読み終えたら返す（読みが例外を投げても、その記録が例外を投げても返す。PR #693 のレビュー）。元が空いていなければ、読みを取らずに戻る。そのため、同時に読むワーカーは、今までどおり多くても 10 本である。元を返したワーカーは、元がなくて読みを取れなかったワーカーがいたら、求めた読みのプールを起こす（別のプールのワーカーは、元が空いたことを知らずに眠っているため）。退けた「並べ替えの元を、ワーカーのスレッドごとに持つ」（`design-decisions.md`）とは違い、枚数はスレッドの数によらず固定である
    - **送り先**: 送り先は 10 ページ分（655,360 点）の領域で、2 のべきの大きさの buddy で取る。単位は 128 点（段 1/512 のページ）で、ページ 1 枚（65,536 点、512 単位）ごとの木が 10 本ある。読みは、ページが持つ点の数以上で最も小さい 2 のべきの単位の数を取る。比 2 の段 s のページは s × 65,536 点以下なので、全部の点のページの段では無駄がない（写しの最後の短いページだけが切り上げの分を使う）。計測だけが使う比 √2 の間の段（1/√2 など）は、上の 2 のべきに切り上げる（段 1/√2 のページの 46,340 点は 65,536 点の場所を使い、同時に読むのは 10 ページになる）。点を持たないページ（段 1/512 で 512 点に足りない写しの最後のページ）は、送り先を取らない。空きは隣どうしがまとまらないと使えないので、バイトで数えても、全部の点のページの読みは、まるごと空いた木 1 本を要る（小さい読みが木ごとに 1 つずつ残ると、空きの合計が 9 ページ分を超えても入らない。最初に合う所から取るので、小さい読みは番号の小さい木に詰まり、起きにくいが、保証はしない。PR #693 のレビュー）。領域に要るだけの空きがなければ、まずプールの破棄が空けて計画のスレッドがまだ空けていない読みを空け、次に譲る読みを 1 つずつ取り下げては取り直す（上の「6 本目の実装」の「読みの順」の優先のまま。buddy の隣どうしがまとまって空くまで）。それでも空かなければ、その求めは次のフレームに回る（暫定の印が残る。待つヘッドレスの `Render` は、同じ回の `Draw` の後に求め直す。下の「ヘッドレス」）。取り下げた読みは戻さず、次のフレームに求め直す（限界: 取り下げても入らなかった求めの分、読みを失う）。同じフレームに、同じ向きの読みが同じかより大きい送り先で断られたら、その後の求めは、計画のスレッドが場所を空けるまで探さずに次のフレームに回す。ワーカーが読み終えて空けられるようになった読みでは、この省きは下りず、次のフレームの初めに下りる（限界）
    - 読みの求めは、ページが持つ段（`Points` の層の先頭の割合。上の「`Points` と予算」）も持つ。段の欄は、段を求める最初の使い手と一緒に 6 本目で足した（Issue #603 の 2026-11-22 のオーナーの決定、Issue #674）
    - ステージングは、並べ替えの元の 10 枚と送り先の 10 ページ分で、20 × 786,432 B = 15,728,640 B（15.0 MiB）のまま変わらない。キャッシュが最初にページを求められたときに 1 度確保し、伸ばさない（行 R3a の、4 MB から伸びるステージングと 1 ページ分の並べ替えの元に代える）。記録と辞書と送り先の表は、キャッシュごとに、ステージングとは別に約 0.85 MiB を使う（Issue #682 の計測: 最初の求めが、ステージングの 15,728,640 B のほかに 886,456 B を確保した。プールの読みの仕事の登録と、ページの場所の表の最初の 16 個も入る）。行 R3b1 の Issue #711 から、点のページの送りの並び（5,120 個、61,464 B）もこのときに取り、ページの場所の表は、計画がスナップショットを取り込むときに上限の大きさで取る（§8.5 の決まり 1）
    - 退けた形（Issue #682 の 2026-11-29 の決定）: 記録を 20 個にして、送り先を半ページの単位で取る形（段 1/4 でまた枠の半分になり、1e9 点の段 1/64 はほとんど直らない。「バイトで数える」と合わない）、記録を段 1/64 までの 640 個にする形（段 1/128 より下で 10 ページ分に届かず、上限がこの機械の読みの速さから決めた値になる）
  - 2 フレーム分にしたのは、ページキャッシュにない写しでも 1 フレーム 5 ページの送りを保つためである。1 ページの読みは、ページキャッシュにある写しで 0.42〜0.57 ms、ない写しで 2.46〜2.88 ms だった（掃引 4）。ない写しでは、5 ページに 12〜14 ms かかり、1 本のワーカーでは保てない。1 ページ 17.70 ms だった回では、10 本でも届かない
  - **読みの場所の状態**: 計画のスレッドとワーカーが触る。ワーカーは「求めた」から「読んでいる」への遷移を CAS で勝ってから読む。CAS の前に、計画のスレッドが読みを取り下げて別のプールの索引のページに求め直していたら、勝ったワーカーは「求めた」に戻し、その読みのプールを起こす（そのプールのワーカーは、戻す前の間に読みを飛ばして眠りうるため。PR #614 のレビュー）。計画のスレッドが空けた場所（送った後、取り下げ、手放し）は、スナップショットとプールを持ち続けない

    | 状態 | 次の状態と、変える側 |
    | --- | --- |
    | 空き | 求めた（計画のスレッド。`PointPages.Request` が、常駐していないページに場所を取る） |
    | 求めた | 読んでいる（ワーカー）。空き（計画のスレッドが取り下げる） |
    | 読んでいる | 読み終えた（ワーカー） |
    | 読み終えた | 空き（計画のスレッド。送る予定に入れてバックエンドが送った後か、送らずに捨てた後） |

  - **要らなくなった読み**（7-4）: 「求めた」のままの読みは、そのページが直近のフレームで求められていなければ、計画のスレッドが取り下げる。フレームはキャッシュのフレームで、Issue #656 から tick である（下の「キャッシュを分け合う計画」の「読みの場所」）。「読んでいる」読みは、最後まで読む。「読み終えた」ページは、直近のフレームでまだ求められていれば、1 フレーム 4 MB の中で送る予定に入れ、求められていなければ送らずに場所を空ける。計画がスナップショットを手放した後（`Points.Forget`）と、装置が失われた後（`Reset`）に読み終えたページは、世代の番号で見分けて捨てる。読みの場所は世代の番号を持ち、求めはそのときの番号を覚える。キャッシュは、手放されたスナップショットの読みの場所の番号を進め、装置が失われたときは全部の場所の番号を進める。読み終えたときに番号が違うページは、送らずに捨てる
  - **待ち**（7-5）: 誰も読みを待たない。読みの仕事は、読む間、スナップショットの参照を自分で 1 つ持ち（§3.4 の「参照の数」）、終わりに返す。計画の `Release` と `Drop` は、求めを取り下げて世代の番号を進めるだけで戻り、索引の `Dispose` も読みを待たない（読みの仕事は索引の仕事ではない）。写しは、読みが参照を返した後に解放される。プールの `Dispose` だけが、スレッドの終わりを待つので、処理中の読み（ワーカー 1 本につき 1 ページ）を待つ。その長さは 1 ページの読みである。実装（Issue #603）で、ページキャッシュにない 1e9 点の写しを読む途中（読みの場所が 10 個とも使われているフレームの次）に呼んだプールの `Dispose` は、5 回とも 0.68〜1.00 ms で戻った。待ちの上限になる 1 ページの読みは、同じ回に場面のスレッドで読んだ冷えたページで p50 3.20〜3.36 ms、最大 4.12〜19.09 ms だった（`docs/benchmarks/r3b2-overlap-budget.md` の「4 本目」。不変条件 7）
  - **読みの例外**（Issue #603 の 2026-11-22 のオーナーの決定）: ワーカーの読みが例外を投げたら、その読みの場所を空け（次に記録するフレームが、送らずに空ける）、例外を層の索引の失敗として記録する（索引が、構築の `Fault` とは別に、読みの最初の例外を持つ）。層は構築の失敗と同じに扱う。描かず、`WorkFailed` を 1 回出し、暫定の印を立てない（失敗した層の、最後の記録で届かなかったページも、印を残さない）。ヘッドレスの `Render` は、その例外を包まずに投げ直す。プールの破棄は、読みの例外に入らない（Issue #603 の 2026-11-27 のオーナーの決定）。プールが破棄されると、そのプールの、求めたがワーカーが取っていない読みは、場所を空けて終わる（ワーカーがもう取らないため）。層は失敗にならない。破棄したプールの索引のページは、もう求めない（読みの場所を取らない）ので、そのページは届かず、エンジンのフレームは暫定のままになる。ヘッドレスの `Render` の読みの待ちは、空けた読みを待たずに戻る（そのあとの段が、破棄したプールの例外を投げうる）。破棄の始まりと求めが重なっても、求めた側が、読みの場所に「求めた」を書いた後にプールの破棄を見直し、始まっていたら自分で空ける。キャッシュを切り離したとき（持ち主の破棄）も、求めたがワーカーが取っていない読みを取り下げる
  - **ヘッドレス**（7-6）: ヘッドレス（`Waits`）も同じ道で、ワーカーが読む。`Render` は、その中で読みの終わりを待ちながら、読み終えたページを送ることを、画面に要るページが全部常駐するまで繰り返す。1 回に送るのは、同時に読むバイトの、全部の点のページ 10 枚分までである。行 R3a の、1 回の `Render` が呼び出しのスレッドで全部のページを読む形はやめる。1 回の `Render` は、バックエンドの 1 つのフレームの中で、記録と描画を繰り返す（回ごとに、計画が記録し直し、バックエンドが描画の中でページを送る）。行 R3b4 から、回は 1 つの tick の中の段で、キャッシュのフレームを進めない（§8.4 の「tick の中の段」）。続けるのは、読みが処理中だったとき、読み終えて、そのフレームが送れずに断ったのではないページがあるとき、そのフレームがページを送り、なお届かないページがあったときである。どれでもなければ終わる（予算に入らないページしか残らないときも、ここで終わり、暫定の印が立つ。下の「待つ `Render` の印」）。安全弁として、待ちが続けると言った後の 1 回で、計画が 1 度も記録しなかったら（図では、どのプロットも記録しなかったら）、繰り返しをやめて戻る（Issue #603 の 2026-11-27 のオーナーの決定。例外にはしない）。記録しない回はページを求めも送りもしないので、そのあとの回もすべて同じになる。同じバックエンドのキャッシュに、ほかの描画が求めた読み終えたページが残る場合に、この形で終わる。回の数にも上限を置く（Issue #688 の 2026-11-29 のオーナーの決定）。上限は 4 × ⌈予算 ÷ 同時に読むバイト（7,864,320 B）⌉ + `Auto` の層の数 + 2 回で、既定の予算 256 MiB では 142 回と層の数である。`Auto` の層の数は、仕様の point の層のうち `Draw` が `Auto` のものの数で、図では全部のプロットの層を足す。回は、最初の記録と描画を 1 回目と数え、計画が記録し直すか前のリストを描くたびに 1 回足す。ある回が送るのは前の回が読んだページで、読みの場所はそれを送った後（その回の `Draw` の中の `Sent`）に空く。行 R3b4 から、待つ `Render` は、その回の `Draw` の後に、その回に場所がなく断られた読みを求め直すので（下の「断られた読みの求め直し」）、1 回に同時に読むバイトの分を送る。予算 40 ページを埋める `Render` は 5 回で、既定の予算を埋めるのには約 36 回かかる。Issue #694 の実装で測ると、1e8 点の一様な層を `Points` で全体表示する `Render`（段 1/8 の 1,526 ページ、150,000,000 B）は 21 回で、直す前の 40 回の約半分だった（§9）。行 R3b4 の実装までは、送った回には次の読みを求められず、同時に読むバイトの分を送るのに 2 回かかっていた（Issue #688 の実装で、`NullBackend` の予算 40 ページを埋める `Render` が 8 回、既定の予算で約 70 回。Issue #694）。上限は、予算を埋める回、全部を別の段で送り直す回、`Auto` の層を 1 回に 1 層ずつ戻す回に、同じだけの余裕を足した値で、正当な `Render` はここに届かない（予算 40 ページを埋める `Render` は 5 回で、上限は 18 回）。係数は 4 である（Issue #742 の 2026-12-05 の決定 5）。Issue #688 の実装は、2 回かかることを前提に係数を 8 にしていた。求め直しの実装（Issue #694）で 1 回に 10 ページ分を送ると測れたので（上の 5 回と 21 回）、係数を 4 にした。既定の予算では 142 回と層の数、予算 40 ページでは 18 回である。上限の回を描いた後に待ちがなお続けると言ったら、処理中の読みを待ち終えたところで戻る。安全弁と同じく例外にはしない。絵は最後の回のもので、届かないページがあれば暫定の印が立つ（下の「待つ `Render` の印」）。`PointFraction` は最後の回の決めの値である。読み終えたページは次の `Render` が送り、そこから続ける。変異を入れない入力では、替える層と戻りの規則は回の数を限りなく増やさない（Issue #688 の Result）。上限は、規則を変えて替えと戻りが回ごとに入れ替わるようになっても `Render` が戻るための備えで、戻りの予算の条件（`Needed < room`）を外した変異は、止まらずに上限で戻る
    - **断られた読みの求め直し**（行 R3b4、Issue #742 の 2026-12-05 の決定 1。Issue #694）: 待つ `Render` は、回の `Draw` の後、同じ回の中で、その回に読みの場所がなく断られた読みだけを `PointPages` に求め直させる。記録はし直さない。`Draw` の中の `Sent` が、送ったページの読みの場所を空けているので、求め直した読みはその場所を取れる。この道は待つ `Render` だけのもので、表示の道（`PlotEngine`）は求め直さない。読みの寿命と読みの場所の大きさ（§8.4 の「読みの寿命と読みの場所」、Issue #710 の決定 1）、1 tick に 4 MiB の上限（下の「1 tick に送る量」）、表示の道は変えない。断られた鍵の一覧は前もって確保しておくので、求め直しは確保しない（不変条件 3）。一覧は読みの記録の数と同じ 5,120 個で、ステージングと一緒に `Make()` で 1 回だけ確保する（Issue #742 の決定 11）。断られた求めは読みの記録を取らないので、1 回の記録で断られる鍵の数は記録の数に縛られず、1e9 点の全体表示では 5,120 を超えうる。そこで、一覧には断られた順に先頭の 5,120 個だけを入れ、超えた分は入れない（Issue #742 の決定 13、PR #743 のレビュー）。求め直しで通る読みは、どれも読みの記録を 1 つ取るので、通るのは記録の数の 5,120 個までである。超えた分は、その求め直しでは、どれも通らない。入れなかった鍵は、その回の記録で届かないページとして数えられたままなので、回を続けるかの判定と、最後の回の後の暫定の印（下の「待つ `Render` の印」）は、一覧に入れたかで変わらない。次の回の記録が、それらを求める。求め直しは、記録の求めが読みを求める前と同じ調べをし、今は GPU にあるページ、読みがすでに持つページ、満ちたと分かっているフレームの GPU にないページを求めないので、記録をし直さずに、次の回の記録が求めるものだけを求める（Issue #742 の決定 15）
    - **待つ `Render` の印**（行 R3b4、Issue #742 の 2026-12-05 の決定 2・3・7・8。Issue #739）: 待つ `Render` は、最後の回の後に 1 回、表示の道と同じ判定（`RecordedProvisional()`: 場所のないページ、届かない密度タイル、段より短いページ）で暫定の印を置く。回数の上限に当たって終わったときも、同じ条件で立つ。`HeadlessRenderer` は、公開の読み取り `bool IsProvisional { get; }` でこの印を読ませる。値は最後の `Render` の結果である。最初の `Render` の前は false で、例外を投げた `Render` の後は前の値を残す（`PointFraction` と同じ形）。`Render(RenderList)` と `Clear` では変えない（Issue #742 の決定 10）。`Render(FigureSpec)` の後は、図のどれか 1 つのプロットの計画で印が立っていれば真にする（`PlotEngine` と同じ OR）。印の変わりを知らせるイベントは作らず、読み取りだけにする。XML ドキュメントには「最後の `Render` の結果。読み終えたページは、次の `Render` が送って続ける」と書く。待たない計画は、フレームごとに印を置く。待つ計画は、回の途中では印を置かず、最後の回の後に `HeadlessRenderer` が呼ぶ `MarkRounds` で 1 回だけ置く（Issue #739）。待つ計画は、印が立っていても、次の `Render` で学び直さない。学び直すと回ごとに記録し直すので、安全弁が回を終えなくなるからである
- **セルの表**（決定 O4）: セルの表は行 R3a の形のままで、記録のたびに常駐のセルの全部を書く。セルの数に、定数の上限を置く
  - **上限**（問い 1）: 131,072 個である。層の部分のセルの合計で数える（セルの表は部分ごとにあるので、部分ごとに数えると 64 部分で 64 倍になる）。部分ごとの取り分は、構築の前に行数の比で決める。部分 i の上限は 1 + ⌊(131,072 − p) × nᵢ ÷ N⌋ で、nᵢ は部分の行数、N は層の索引の道の部分の行数の和、p は層の部分の数である。どの部分も根のセルを持ち、取り分の和は 131,072 を超えない（ファセットのパネルの部分も、1 つの層の部分として足す。Issue #603 の 2026-11-22 のオーナーの決定）。層の部分は、層を作るときにそろって作られるので、最初の構築の前に N が決まる。スナップショットは、あとから変えない。表は、1 つの層で多くても 131,072 × 24 B = 3,145,728 B（3.0 MiB。Issue #472 の決定の「約 3.1 MB」は、この値を指す）である。一様な分布の見積もり（点の数 ÷ 32,768 の 1〜4 倍。1e9 点で 30,518〜122,070 個）と、下の実測が入る
  - 取り分を超える部分は、常駐のセルを上の段のセルで止める（点の数が 32,768 を超えるセルができる）。止める段は、セルの数が取り分以下になる最も深い段 L である。L より深いセルは、L の段の祖先 1 つにまとめ、L とそれより浅い段で止まっていたセルは、そのままである。段を 1 つ深くしても、分かれる行には点のある子があるので、セルの数は減らない。根だけなら 1 つなので、取り分が 1 に届かない部分も、根の 1 つを持つ（Issue #603 で実装した形。取り分ちょうどの部分は止めない）。止めたときの精度（上の「限界」。セルが広いほど、深い拡大で点が目盛りに寄る）と、ブロックと見えるブロックへの影響（見えるかどうかをセルで決めるので、描く点が増える）は、実装（Issue #603）で確かめた。上限なしで 186,039 個のセルになる 2e8 点（ハローのある塊）は、上限で 125,464 個に止まり、塊の芯を幅 1e-12 まで拡大した画面の点のずれ（倍精度で写した位置との差）は最大 0.0003 px（上限なしは 0.0001 px）だった。芯の近くのハローの点（芯から 2^-21）だけを見る画面では、その点のセルが芯のセルにまとめられたので、描く点が 32,768 から 65,536 に増えた。GPU 時間は、どの画面も上限ありとなしで同じ大きさ（p50 1.5〜4.6 ms）だった（`docs/benchmarks/r3b2-overlap-budget.md` の「4 本目」）
  - **1 フレームの送り**（問い 2）: セルの表は、`FrameUpload`（4,194,304 B、4 MiB）に数えない。1 つの層の 1 フレームの送りは、多くても 4,194,304 B ＋ 3,145,728 B = 7,340,032 B（7.0 MiB。Issue #472 の決定の「約 7.1 MB」は、この値を指す）である（不変条件 2）。層が複数あれば、表は層ごとに足される。数えると、1e9 点（表 1,572,864 B）で 1 フレームに送れるページが 5 から 3 に減り（(4,194,304 − 1,572,864) ÷ 786,432 = 3.3）、常駐するまでのフレームが増える
  - **計測**（掃引 4。1e9 点）: 常駐のセルは、一様な分布で 65,536 個、塊の分布で 66,856 個だった。表は 1 フレーム 1,572,864 B と 1,604,544 B（24 B × セルの数。どちらも 1.5 MiB）で、要件 R-1 の「数 MB 以下」に入る。セルの数は点の数と分布で決まり、画面では決まらない（1/10 まで拡大しても同じ数を書く）。`IndexedPointPlan.Record` の時間は、写しの読みを引いて p50 2.2〜3.7 ms だった。この値は、読んだページを並べ替える時間と場所を探す時間を含み、表だけの時間は分けていない。表だけの時間は、実装（Issue #603）で、表を書かないビルド（走査の中の記録の値と、リストへの写しを抜いたもの）との差として測った。ページが全部常駐した止まった視野を記録して描かないフレームで、1e9 点の一様（65,536 個、1 フレーム 1,572,864 B）が p50 1.12〜1.26 ms、塊（67,991 個、1,631,784 B）が 0.66〜1.05 ms で、そのうち走査の中で記録の値を求める分が 0.57〜1.00 ms だった（ほかのプロセスが 3.5〜15.5 コアを使う機械で、`docs/benchmarks/r3b2-overlap-budget.md` の「4 本目」）
- **予算が満ちたフレーム**（Issue #472 の 2026-11-14 の決定）: 予算が満ちたフレームの仕事は、見えるページの数に比例させない。あるフレームで追い出せる場所がないと分かったら、`PointPages.Request` は、そのフレームの残りの求めに、場所を探さずに −1 を返す。Issue #656 から、フレームは tick で、同じ tick に後から描く計画の求めにも −1 を返す（下の「キャッシュを分け合う計画」）
  - **実装**（5 本目、Issue #627）: 追い出せる場所がないことは、数で知る。キャッシュは、今のフレームで使ったタイルの場所とページを数えておき、常駐していないページの求めで、予算にそのページが入る余りがなく、置いてある全部を今のフレームで使っていれば、何も探さずに、そのフレームは満ちたと決める。バイトの余りを作るための追い出しが、今のフレームで使っていないものを 1 つも見つけなかったときも、満ちたと決める。タイルの形式の配列に場所がないだけで追い出せなかったときは、満ちたとしない（PR #638 のレビュー。予算にはページのバイトの余りが残りうるため）。満ちたフレームの残りの求めは、読みの場所も探さず、読みも求めずに −1 を返す（読み終えても、そのフレームには送れないため）。求めの続かなかった読み終えたページは、次のフレームの初めに、送らずに場所を空ける（「要らなくなった読み」）。そのため、次のフレームで予算に余りができても、そのページは読み直しになり、届くのが 1 フレーム以上遅れる（PR #638 のレビュー）。ヘッドレスの待ちは変えていない。満ちたフレームで求めの続かなかった読み終えたページは、次の回の初めに場所を空けるので、回はそこで終わる。行 R3b4 から、回は tick の中の段で、キャッシュのフレームを進めないので、満ちたと決めたことも回をまたいで続く（§8.4 の「tick の中の段」、Issue #710 の 2026-12-05 の 3 回目の決定 4 の (h)）
  - **理由**（掃引 4）: 試作の予算 1 GiB（1,365 ページ）が埋まった後の、読むページのないフレームで、`Record` が 19〜42 ms かかった（一様な 1e9 点の全体表示。3 巡の p95 は 19.23〜30.75 ms、最大は 24.74〜41.94 ms）。コードを読んだ限りでは、`Request` は、常駐していないページを求められるたびに、追い出せる場所を全部の場所から探してから −1 を返す。全体表示では見えるページが 15,259 あるので、1 フレームに約 13,900 回 × 1,365 個の走査になる。この走査だけを抜いた時間は、試作では測っていない
  - **結果**（5 本目、Issue #627）: 製品の 4 本目までのコードは、追い出せる場所を、読み終えたページを送るときにだけ探していたので（1 フレームに多くて読みの場所の 10 回）、試作の求めごとの場所の走査はなかった。残っていたのは、常駐していないページの求めごとの、読みの場所の 2 回の探し（10 個ずつ）である。一様な 1e9 点の全体表示の `Points` の層（見える 15,259 ページ、常駐の 341 ページ）を、予算が満ちてから記録して描かないフレームで 600 フレームずつ、直す前の形（満ちたフレームの判定を外したビルド）と交互に 3 回ずつ測った（NativeAOT、ほかのプロセスが 14.3〜15.7 コアを使う機械で）。フレームの CPU 時間の p50 は、直す前の 5.001〜5.140 ms から 4.637〜4.922 ms になり、続けて流した 3 組のどれでも 0.22〜0.41 ms 短い。2 巡目で測った層の記録の時間（`Record`）の p50 は、2.198〜2.277 ms から 1.672〜1.945 ms になった。1 フレームに 14,918 回ある常駐していないページの求めのうち、探した求めは 14,918 回から 0 回になった。確保はどちらも 0 B だった（`docs/benchmarks/r3b2-overlap-budget.md` の「5 本目」）
- **キャッシュを分け合う計画**（Issue #656 の 2026-11-28 の決定。実装は、行 R3b2 の重なる層の和の後、6 本目の前に入れる Issue で。記録せずに前のリストを描く計画が印を付け直す形は、PR #658（Issue #636）の仕組みに頼るので、実装は PR #658 のマージの後に始める）: 1 つのキャッシュ（`ResidencyCache`）を、複数の計画が使うことがある。WPF は UI のスレッドごとに 1 つのバックエンドを全部の `HyperPlotView` で共有し（§7.2 の「バックエンドの持ち主」）、アプリは 1 つのバックエンドに 2 つの `PlotEngine` や `HeadlessRenderer` を置ける。ここでいう計画は、1 つのプロットの計画（`PlotPlan`）か、図の計画（`FigurePlan`）である。図は、全部のプロットを合わせて 1 つの計画と数える（図のプロットの計画は、キャッシュのフレームを始めない）。バックエンドは 1 つのスレッドで使うので（§5.2）、分け合う計画はどれも同じスレッドで描く
  - **行**: この項と、§5.3 の「GPU の先行」、§7.1 の「tick を飛ばす」が行 R3b2 に送った仕事（Issue #686・#671・#694 を含む）は、行 R3b4 に移した（オーナーの決定、2026-11-29）。行 R3b4 は、これらが分け合う tick を 1 つの形にした（§8.4、Issue #710 の 2026-12-05 の決定）。この項の tick に関わる規則は、§8.4 の形をキャッシュについて書いたものである
  - **直す前の形**: 5 本目（Issue #627）までは、キャッシュのフレームは計画が記録するたびに 1 つ進み、予算は計画ごとに 1 つだった。2 つの計画を交互に描くと、次の 3 つが決まって起きた（Issue #656 の Result。試作のブランチ `spike/656-shared-cache` の 66232a6、push していない。コミットはタグ `r3b2-shared-cache-spike` で残す。Debug、JIT、`NullBackend`。WARP と WPF では確かめていない）
    - 読みの取り下げ: 1 つのバックエンドに 2 つのエンジンを置き、1 tick に A、B の順に描くと、A（`Points` の 3 ページ）は、索引ができてから 200 tick の間ずっと暫定のままだった。読みは 597 回（毎 tick 約 3 回）で、送ったページは 0 である。B も `Points` の 3 ページにすると、A も B も暫定のままで、読みは 1,185 回だった。A だけなら、索引ができた 2 tick 後に送り、読みは 3 回だった。A がフレーム f に求めた読みは、B の記録でフレームが f+1 になり、A の次の記録（f+2）で取り下げられるか、読み終えても送られずに捨てられる
    - 予算の合計のずれ: 予算を 22 ページと 1 面にした場面（場面 T）で、単独なら生の点の B の `Auto` の層（22 ページ）は、A（1,024 × 1,024 のラスタ）を先に描くと、A のタイル 5 面（1,331,280 B、1.27 MiB）が B の合計に入り、密度になった。予算を 7 ページにした場面（場面 P）で、P（`Points` の 5 ページ）の後に Q（`Auto` の 4 ページ）を描くと、Q の合計は自分の 4 ページだけで、Q は生の点のままだった。要るのは合わせて 9 ページで、P のページが追い出された。タイルはほかの計画の分も入り、ページは自分の分しか入らなかった
    - 1 tick に送る量: 1,280 × 1,280 のエンジン 2 つに 2,048 × 2,048 のラスタを描くと、1 tick の最大は 7,987,680 B（7.62 MiB。`FrameUpload` の 4,194,304 B、4.0 MiB の 1.90 倍）で、超えた tick が 4 回あった
    - 同じ 2 つのプロットを 1 つのエンジンの図にすると、3 つとも起きなかった（A は索引ができた次の tick に暫定の印が消え、読みは 3 回。1 tick の最大は 3,993,840 B、3.81 MiB）。図は 1 つのキャッシュのフレームで描き、予算も 1 つだからである。下の形は、計画を分けても、この図の形と同じにする
  - **tick の数え方**: キャッシュのフレームを tick（ホストがビューを 1 度ずつ描く回）ごとにする。tick はバックエンドの tick の物が持ち（§8.4）、ホストが渡す tick の印で始まるか、印がなければ Core が呼ばれる順で見分ける（§8.4 の「tick の始め方」）。キャッシュのフレームは、飛ばさない tick で最初の計画のフレームが始まるときに 1 つ進み、同じ tick に後から始まる計画のフレームは、今のフレームに加わる（§8.4 の「計画のフレーム」）。印のない使い手が A、B、A、B と描けば、フレームは 1、1、2、2 である。A、A なら 1、2 で、使い手が 1 つだけなら、フレームは今までどおり、描くたびに進む。A、B、B、A なら 1、1、2、2 である。キャッシュは、計画ごとに最後に入ったフレームの番号を覚える。進めるときだけ、今の `BeginFrame` の仕事（前のフレームに使ったタイルの場所の数を残し、使った数を 0 にし、読みを取り下げる。下の「読みの場所」）をする。加わるときは、番号を覚えるだけである
    - 計画がフレームに入るのは、層を記録するときと、記録せずに前のリストを描くとき（仕様もビューも変わらない計画）である。マウスだけのフレームで残したプロットを写すフレーム（§5.4）と、描かない tick には入らない。終わっていないフレームの数でエンジンが飛ばした tick（行 R3b4 の Issue #677、§7.1 の「tick を飛ばす」）も、描かない tick である。マウスだけのフレームと飛ばした tick も tick には入るので（§8.4 の「使い手」）、印のない使い手の tick の見分けには数えられる
    - 記録せずに前のリストを描く計画は、リストの項目（タイルの場所、色の表の行、点のページ）に、今のフレームで使った印を付け直す（図の変わらないプロットと同じ形。Issue #636）。同じ tick に後から描く計画の求めが、画面にあるものを追い出さないためである
    - ヘッドレスの `Render` の待ちの繰り返し（上の「ヘッドレス」）の回は、1 つの tick の中の段で、フレームを進めない（§8.4 の「tick の中の段」、Issue #710 の 2026-12-05 の決定 3）。待つ `Render` が何回回っても、その間に描かないほかの計画は静かな計画にならず、その計画が今の tick に使ったタイルとページは、どの回の求めでも追い出されない（下の「今のフレームで使ったもの」。回で進めていた形では、2 回目から前のフレームのものとして追い出せた）。読みの場所と「求めた」（`Wanted`）だけは、回ごとに数える（下の「読みの場所」）。行 R3b2 までは、回ごとにフレームを進め、3 回目からほかの計画が静かになっていた。描かない計画の場所は、今までどおり 2 フレーム（エンジンなら描いた 2 tick）で追い出せる側に入る
  - **今のフレームで使ったもの**: 今のフレームは今の tick である。同じ tick に描いたどの計画が使ったタイルの場所・色の表の行・点のページも、ほかの計画の求めで追い出さない（上の「1 つの LRU」）。予算が満ちたと決めたこと（上の「予算が満ちたフレーム」）も tick の終わりまで続き、同じ tick に後から描く計画の常駐していないページの求めにも、場所を探さずに −1 を返す
  - **tick のずれ**（限界。Issue #664 の 2026-11-28 の決定。行 R3b4 から、tick の印を渡さない使い手だけの限界）: tick の印を渡すホスト（WPF、§7.2）では、印が同じ呼び出しが 1 つの tick なので、キャッシュのフレームはホストの tick とずれない（§8.4 の「tick の始め方」）。印を渡さない使い手では、Core は呼ばれる順しか見ないので、キャッシュのフレームがホストの tick とずれることがある。ある tick に描かなかった計画（静かな計画、マウスだけのフレームで残したプロットを写したエンジン、新しく作った計画）が、次の tick にほかの計画より先に描くと、その計画は今のフレームにまだ入っていないので、前の tick にほかの計画が始めたフレームに加わる。A、B ｜ B ｜ A、B ｜ A、B（A は 2 つ目の tick に描かない）と描けば、フレームは 1、1 ｜ 2 ｜ 2、3 ｜ 3、4 で、その後は「A の tick t+1 と B の tick t」が 1 つのフレームになる（`SharedCacheTests.Frame_PlansDrawnInTurn_MovesOnOnceATick` の ABBABAB）。ずれは、A か B が描かない tick があるか、描く順が変わるまで続く。ずれている間も、各フレームの中の決まり（同じフレームの計画の求めは取り下げない、予算の合計、替える層、1 フレームの送り）は守られる。読みは取り下げられず、絵は誤らない。守られないのは、ホストの tick を単位にした 2 つである: ホストの 1 tick の送りが 2 つのフレームにまたがって `FrameUpload`（4,194,304 B）を超えうる（先に描く A がフレームの残りの枠を使い、後に描く B が新しいフレームの枠を使う）。また、同じホストの tick に後から描く B の求めが、A がその tick に使ったタイルとページを、前のフレームのものとして追い出しうる（A はそれを描き終えているので、その tick の絵は壊れない。次の tick の A は、項目が空いたのを数で見て記録し直す。合わせて予算を超えるときは、替える層の決めで収まる）。退けた形は `docs/design-decisions.md` の「1 つのキャッシュを分け合う計画の予算」にある
  - **読みの場所**: 読みの場所はバックエンドの tick の物が数える（§8.4）。読みが覚える、最後に求められた所（`Wanted`）は、tick の物の段の番号で、キャッシュのフレームを進めるときと段を始めるときに 1 つ進む。段のない tick では、tick を表す。待つヘッドレスの `Render` の回（段）では、段ごとに数える（§8.4 の「段の見分け方と段の番号」）。段の初めに、前の段で求められなかった「求めた」読みを取り下げ、前の段で求められなかった読み終えたページを送らずに空ける（キャッシュのフレームは進めない。§8.4 の「tick の中の段」）。読みの寿命と読みの場所の大きさは変えない（§8.4 の「読みの寿命と読みの場所」、Issue #710 の 2026-12-05 の 3 回目の決定 1）。フレームを進めるときに、終わった tick で求められなかった「求めた」読みを取り下げ、終わった tick で求められなかった読み終えたページを、送らずに空ける（上の「要らなくなった読み」の規則のまま、単位が tick になる）。A の求めは、同じ tick の B の記録では取り下げられない。描くのをやめた計画の求めは、描かなかった tick の次の tick を始めるときに取り下げられる
  - **予算の合計**: 予算はキャッシュに 1 つである。描いている計画の合計は、次の 3 つの和である
    - 前の tick のタイルのバイト: 前の tick に、そのキャッシュの全部の計画が使った 2 つの形式の場所の数 × 266,256 B（上の「予算」の数え方のまま）。ほかの計画が今の tick に使い始めたタイルは、次の tick から入る。1 つの計画のタイルを次のフレームから数えるのと同じ遅れである。キャッシュそのものは予算を超えない（場所を作れない求めは −1 を返す）。遅れのため、予算ぎりぎりの tick では、描いている計画が生の点を選び、置けないページが 1 フレームだけ暫定で描かれることがある。その間の送りも 1 tick 4,194,304 B までなので、無駄に送る量はそれで抑えられる。ほかの計画の最後の値（下）も、その計画が今の tick にまだ描いていなければ 1 つ前の tick の値で、同じく 1 tick 遅れうる。場面 T では、A と B を描く最初の tick の B は生の点から始まり（A のタイルはまだ前の tick にない）、B のページは入る分だけ描かれて暫定の印が立つ。次のフレーム（エンジンなら次の tick、待つヘッドレスの `Render` なら次の `Render`。行 R3b4 から、回は tick の中の段で、前の tick のタイルのバイトは回をまたいで変わらない。§8.4 の「tick の中の段」、Issue #710 の 2026-12-05 の 3 回目の決定 4 の (h)）に B の合計に A のタイルが入り、B は密度になって、暫定の印が消える
    - 描いている計画の層の、今の走査の要るバイト（上の「予算」の「合計」のとおり。図なら全部のプロット）。記録せずに前のリストを描く計画は、前のフレームの走査の結果を、今のフレームのものとして使う（ビューと仕様とスナップショットが変わらないので、走査し直しても同じ結果になる。Issue #636 の直しと同じ）
    - ほかの計画の最後の値: 最後に入ったフレームが今か 1 つ前のフレームである計画の、最後の決めで生の点で描くと決めた層（`Points` の層、生の点の `Auto` の層、密度を持たない索引の道の層）の要るバイトの和。計画は、決めの終わりにこの和と、そのフレームの番号を覚える。場面 P では、Q の合計は Q の 4 ページと P の 5 ページの 9 ページで、予算の 7 ページを超え、Q は同じ tick に密度になる。P のページは、Q の密度タイルが予算の残り（2 ページ分の 1,572,864 B、1.5 MiB。面なら 5 枚）に入る限り、追い出されない
    - 静かな計画（今のフレームにも 1 つ前のフレームにも入っていない計画）は数えない。描かない計画が、描く計画の予算を減らし続けないためである。静かな計画のタイルとページは、今のフレームで使っていないので、ほかの計画の求めで追い出されうる。その計画は次に描くとき、リストの項目が記録の後に空いていないかを数で確かめ（Issue #636 の直し）、空いていれば記録し直して、また合計に入る。追い出されていなければ、前のリストをそのまま描き、前の走査の結果で合計に入る
  - **替える層**: 替えるのは、今描いている計画の層だけである。ほかの計画の層は、最後の描き方のまま、最後の値で合計に入る。合計が予算を超えたら、描いている計画の生の点の `Auto` の層を、上の「替える順」で密度に替える。戻すのも描いている計画の層だけで、戻りの条件（合計にその層の要るバイトを足しても予算の 0.8 倍を下回る）の合計にも、ほかの計画の値が入る
    - そのため、合わせて予算を超える 2 つの計画では、合計が予算を超えたフレームに描いている側（たとえば、後から描き始めた計画）の層が替わる。ほかの計画の層のほうが大きくても、そちらは替えない。替えた後は、どちらの計画の合計も予算の中に入るので（どちらの計画も、ほかの計画の層を除けば予算に入るとき）、tick ごとに記録し直すことはない。描く順が tick ごとに変わっても（A、B の次に B、A）、替わる側は入れ替わらない。密度になった B が戻るには、合計に B の要るバイトを足しても予算の 0.8 倍を下回らなければならず、A が数えられている間は、A と B を合わせて予算を超えるので戻らない。生の点の A の合計は、密度の B を 0 と数えるので予算の中に入り、A は替わらない。替わる側が入れ替わりうるのは、片方が静かな計画になったときだけである（たとえば A が 2 tick 描かれず、B の合計が B だけになって、B が戻りの条件で生の点に戻る。その後に A が描けば、合計を超えさせた A が密度に替わる）。そのときも、替えるには合計が予算を超え、戻すには予算の 0.8 倍を下回る必要があるので、入れ替わりは、片方が静かになるか、また描き始めるたびに多くて 1 回で、tick ごとには起きない記録せずに前のリストを描く計画は、予算がその層に前の記録と違う描き方を選んだ tick にだけ、記録し直す（Issue #636 の形）
    - 描いている計画の `Auto` の層を全部替えても超えるときは、その計画の `Points` の層を間引く（上の「`Points` と予算」、6 本目）。f は、1 つの図と同じ式で、キャッシュを分け合う全部の計画で 1 つにする（Issue #664 の 2026-11-28 の 6 本目の前の決定）: f = (予算 − 前の tick のタイル − 生の点で描く `Auto` の層の要るバイト（描いている計画の層と、ほかの計画の最後の値）) ÷ (描いている計画の `Points` の層の要るバイト + ほかの計画の `Points` の層の要るバイトの最後の値)。ほかの計画の `Points` の層は、間引く前の要るバイトで、残りの予算から引かずに分母に足す。そのため、どの計画が描いても、描く順によらず同じ f になり、計画を分けても図と同じ段を描く。f はほかの計画の段を読まず、ビューで決まる要るバイトだけで決まるので、計画どうしで引き合って揺れない。ほかの計画の最後の値は 1 tick 古いことがあるので、そのときは段のバイトの合計が残りの予算を 1 tick だけ超えうる（キャッシュは場所を作れない求めに −1 を返すので、キャッシュそのものは予算を超えない。タイルの 1 tick の遅れと同じ種類）。段は層ごとに覚えるので、同じ f でも、帯の中では計画ごとに段が違うまま残りうる（1 つの計画の中の新しい層と古い層と同じ）。計画は、最後の値を 2 つ書く: 生の点の `Auto` の層の要るバイト（引く値）と、`Points` の層の要るバイト（分母に足す値）。Issue #680 の実装から、時間の和のための 2 つの値を加えて、4 つ書く（下の「tick の時間の和」の「最後の値」）。密度を持たない索引の道の層（polar）は `Points` と同じに数える（行 R3e2 がその層を作るときに、`Share.Counted` として入れる。6 本目の時点では、索引の道の polar の層はない）。退けた形: ほかの計画の間引く前の要るバイトを残りの予算から引く形（どちらの計画も無駄に少なく描き、片方だけで予算を超えると、どちらも何も描けない）、ほかの計画の持っている段のバイトを引く形（先に描いた計画が取り、後の計画は小さい段のまま残る。`Auto` の計画が間引いた余りで生の点のまま残り、`Auto` を先に替える規則と逆になる）。6 本目（Issue #674）で入れた。それまでは、合わせて予算を超える `Points` の層を持つ 2 つの計画は、1 つの計画の 2 つの `Points` の層と同じく、入るページだけを描き、暫定の印が残っていた。ほかの計画の値が 1 tick 古いために、ある計画の段のページが置けない tick は、その計画のフレームが暫定になる（その tick は予算が満ちたと決まりうる）。先に描いた計画が新しい f で段を下げ、長いページを短く作り直すと、置けなかったページが届いて印が消える。先に描いた計画は、長いページで新しい段を描くので、暫定にならない（`SharedCacheTests.SharedShare_PagesThatFitNowhereForATick_AreProvisionalOnlyUntilPlaced`。PR #673 のレビュー）
  - **同じ値のときの順**: 計画は、キャッシュに登録した順の番号（`long`、1 から。使い回さない）を持つ。予算の並び（下の「予算の並び」）は描いている計画の層だけを持つので、違う計画の層は、プロットとパネルの番号が同じでも、同じパネルの和に入らず、替える順と戻す順で比べられることもない。そのため、予算の層の鍵は、プロットの番号（図の中の番号。1 つのプロットは 0）と層の番号の順で、パネルの鍵は、プロットの番号とパネルの番号の順であり、計画の番号は鍵に入らない（Issue #664 の 2026-11-28 の決定の細部 3。PR #668 のレビュー）。要るバイトが同じ層の替える順と戻す順は、この鍵の小さい順である。tick の時間の和（下。Issue #661）でも、ほかの計画の層は最後の値の和として入るだけで並びに入らないので、$\hat{T}$ が同じ層の替える順と戻す順も、描いている計画の中のこの鍵の順である。計画の番号は、登録の番号として試験と診断が読む
  - **予算の並び**: 予算（`PointBudget`）はキャッシュに 1 つで、計画は自分のものを持たない。走査した層の並びは、描いている計画の層だけを持ち、計画がフレームを始めるたびに空にする（同じフレームに先に入った計画の層は、並びに残らず、その計画の最後の値として合計に入る）
  - **1 tick に送る量**: `FrameUpload`（4,194,304 B、4 MiB）は、tick に当たる。送りのバイトの数はバックエンドの tick の物が持ち、tick を始めるときに 0 にする（行 R3b4、§8.4 の「1 tick の送り」。行 R3b2 では、キャッシュがフレームを進めるときに 0 にしていた。飛ばした tick は何も送らないので、数は同じになる）。タイルとページの求めは、この数と、置いてまだ送っていないバイトの数（バックエンドの `Sent` が戻す数）の大きいほうで枠を見る。後者は、送る前にフレームが進んだとき（描かない `Render` を挟んだときなど）に、送るのを待つバイトが枠を超えないためである（PR #668 のレビュー）。バックエンドが送った後の `Sent` は、書き込み用の領域とステージングを空けるが、この数は戻さない。`Sent` を呼ばないバックエンド（送らずに描くもの）では、置いてまだ送っていないバイトの数が減らないので、4,194,304 B を置いた後は、新しいタイルとページを置けない（PR #668 の前の、送るのを待つバイトだけで見た形と同じ。PR #668 のレビュー）。試験のバックエンドは、送るたびに `Sent` を呼ぶか、`Unbounded` で枠を外す。同じ tick に先に描いた計画が枠を使うと、後の計画のタイルとページは次の tick に回る（暫定の印）。取り分は描く順で決まり、先に描く計画の送りが済むまで、後の計画の送りは待つ（Issue #656 の 2026-11-28 の決定、PR #662 のレビュー）。先に描く計画が毎 tick 枠を使い切る間（新しいタイルが出続けるパンやズームの間）、後に描く計画のタイルとページは次の tick に回り続け、後の計画は暫定のままになる。これは限界として残す。後の計画も、暫定の印つきで置いてある粗い段のタイルを描き、描き直しを頼み続けるので、絵は壊れない。図のプロットどうしも、今は同じ枠をプロットの順に使っているので、計画を分けても図と同じ形になる。全部の計画を合わせて、1 つの tick に 4,194,304 B を超えない。tick の印を渡すホストでは、tick はホストの tick なので、ホストの 1 tick に 4,194,304 B を超えない（Issue #710 の 2026-12-05 の 2 回目の決定 1）。印を渡さない使い手の tick がずれている間（上の「tick のずれ」）は、ホストの 1 tick が 2 つの tick にまたがり、超えうる（Issue #664 の 2026-11-28 の決定）。分け方は描く順のままで、後の計画が待たされ続けることは、行 R3b4 の限界として持つ（同じ決定 1）。後の計画の送りが先の計画のパンの間ずっと 0 B のままであることを計測か報告が示したら、分け方を Grill で問い直す（§8.4 の「1 tick の送り」、`docs/roadmap.md` の行 R3b4）。行を閉じる計測（Issue #758、`docs/benchmarks/r3b4-shared-gpu.md` の「1 tick の送り」）では、この条件は起きなかった。後の計画は先の計画のパンの間に送りを受け、ジャンプから 28〜33 tick で暫定の印が消えた。ヘッドレスの待つ `Render`（`Unbounded`）は今のまま枠を見ず、セルの表は今のまま枠に数えない
  - **tick の時間の和**（Issue #661 の 2026-11-28 の決定。実装は Issue #680。行 R3b2 の 6 本目（Issue #674）の後、7 本目の前に入れた）: 同じキャッシュを使う計画は、同じ GPU で描く。1 つの tick に 2 つのエンジンが続けて描くと、tick の GPU 時間は 2 つのフレームの和になり、2 つのフレームは GPU の上で重ならない（下の「計測」）。そのため、時間の条件は、パネルの和ではなく、同じキャッシュを使う計画の $\hat{T}$ を tick で足した和で比べる。パネルごとや計画ごとに比べると、どの計画も境目未満なのに、tick の GPU 時間が 16.7 ms を超える。予算の合計（上の「予算の合計」）とパネルの和（上の「重なる層の和」）で直した穴と同じ形である。Issue #680 の実装までは、ほかの計画の層をパネルの和に入れず、同じ GPU で 2 つのビューを描く tick の GPU 時間の合計は見積もらなかった
    - **和**: 描いている計画は、次の和に、バックエンドの `GpuTimeScale`（tick の物の値、§8.4 の「倍率」）と、tick の物が追うクロックの比（上の「クロックを追う比」、行 R3b5）の積を掛けて、14.1 ms と比べる

      $$\hat{T}_{\mathrm{tick}} = 1.56 + \sum_i t_i + \sum_q U_q$$

      $t_i$ は、描いている計画の、そのフレームに生の点で描く `Auto` の層 i の、固定の項の外の項（$6.11\,n_i + 0.0690\,n_{\mathrm{in},i}\,A_i\,\rho_i^{0.37} + 41.17\,n_{\mathrm{c},i} + 0.2107\,n_{\mathrm{e},i}\,A_i$。上の「重なる層の和」の「時間の和」と同じ）である。$U_q$ は、ほかの計画 q の最後の値（下の「最後の値」）である。固定の項 1.56 ms は、計画の数によらず、tick に 1 回だけ数える。1.56 ms は当てはめた式の切片で、1 つのフレームが実際に足す固定の GPU 時間（0.18〜0.19 ms、下の「計測」）ではない
    - **入る層**: 描いている計画の層は、上の「和に入る層」と同じく、そのフレームに $\hat{T}$ を求める `Auto` の層のうち、生の点で描く層である。図なら全部のプロットの層が入り、ファセットの層はパネルの数によらず 1 回入る（$n_i$ と $\rho_i$ は、上のとおり全部のパネルの部分から取る）。`Points` と `Density` の層、密度で描く `Auto` の層、密度を持たない索引の道の層、CPU の道の層は入れない（パネルの和と同じ）。そのため、生の点で描く `Points` の層の GPU 時間は和に入らず、`Points` の層が重なる画面では和が実際の GPU 時間より小さくなる（予算の条件が間接に抑える。Issue #552 の決定の枠のまま。PR #676 のレビュー）。ほかの計画は、最後に入ったフレームが今か 1 つ前のフレームである計画だけを足す。静かな計画は数えない（上の「予算の合計」と同じ）
    - **図のプロット**: 図の全部のプロットの層が 1 つの和に入る。図のプロットは 1 つのターゲットに 1 つのフレームで描くので、別のターゲットに描く 2 つのエンジンのフレームと同じく、GPU 時間は足される。計画を分けても図と同じ形にする（上の「直す前の形」）ので、ほかの計画の層を足して図の中のプロットを足さない形は取らない。図のプロットどうしの GPU 時間は、Issue #680 の実装の PR で測った（§9 の「1 つの GPU を分け合う計画」）: 8e6 点の一様な層を 1 つずつ持つ 2 つのプロットの図（1,920 × 1,080、`Draw = Points`）の GPU 時間の p50 は 20.73〜21.11 ms で、固定の項を 1 回だけ数えた 2 つの層の和 20.36 ms と +0.37〜+0.75 ms で合った
    - **点の数**: `DensityThreshold` と比べる点の数の和は、パネルごとのままで、図のほかのプロットの層も、ほかの計画の層も入れない（上の「和に入る層」）。点の数の上限は画面の中の点の数の上限（要件 P-3）で、GPU 時間の見積もりではないためである
    - **最後の値**: 計画は、決めの終わりに、最後の決めで生の点で描くと決めた `Auto` の層の固定の項の外の項の和 $U$ と、$\rho$ を 4 倍にした同じ和 $U_4$ を書く（参照機の ms。固定の項と `GpuTimeScale` とクロックを追う比は含めない）。上の「替える層」の 2 つの値（生の点の `Auto` の層の要るバイトと、`Points` の層の要るバイト）に加えて、計画は最後の値を 4 つ書く。固定の項を含めないのは、tick に 1 回だけ数えるためである。倍率を含めないのは、読む側の計画が、決めのときの倍率で和の全体を掛けるためである（倍率を変えた後の決めは、ほかの計画の古い値にも新しい倍率を掛ける）。層を 1 つも走査しなかったフレーム（決めが何も選ばないフレーム）は、要るバイトと同じく、どちらも 0 を書く。決めの前に `Render` が例外を投げたら、前の決めの値が残る（要るバイトと同じ）
    - **替える層と順**: 替えるのは、今描いている計画の層だけである。ほかの計画の層は、最後の描き方のまま、最後の値で和に入る（上の「替える層」と同じ）。まずパネルごとに点の数の和を見て（上の「重なる層の和」の「点の数の和」）、残った層で tick の和を見る。和が 14.1 ms 以上なら、描いている計画の生の点の `Auto` の層を、層の $\hat{T}$ の大きい順に 1 つずつ密度に替え、その層の項を和から引き、和が 14.1 ms を下回ったところで止める。$\hat{T}$ が同じ層は、上の「同じ値のときの順」の鍵（プロットの番号、層の番号）の小さい順に替える。描いている計画の層を全部替えても 14.1 ms 以上なら、そこで止める（ほかの計画の層は、その計画が描くときに、その計画の決めで替わる）。予算の合計は、その後に見る（今までと同じ順）
    - **替わる側**: 予算の「替える層」と同じ形になる。どちらの計画の層も単独では境目未満で、足すと超えるときは、和が境目を超えたフレームに描いている側の層が替わる。Result の一様と一様（$\hat{T}$ は 9.86 ms と 9.84 ms、和は 18.15 ms）を A、B の順に描くと、最初の tick の A は、B の値がまだ 0 なので 9.86 ms で生の点のまま、B は和 18.15 ms を見て密度に替わる。次の tick からの A の和は、B の値が 0 なので 9.86 ms で、A は生の点のままである。B は、戻したときの和が 18.15 ms で、11.28 ms を下回らないので密度のままである。描く順が変わっても、替わる側は入れ替わらない。入れ替わりうるのは、片方が静かな計画になったときと、また描き始めたときだけで、そのたびに多くて 1 回である（戻すには和が 11.28 ms を下回る必要があるため）
    - **戻り**: 描いている計画の、密度で描いている `Auto` の層は、その層を生の点に戻したときの tick の和で、時間の 2 つの条件を見る。和が 11.28 ms を下回り、$\rho$ を 4 倍にした和（$1.56 + \sum_i t_{4,i} + \sum_q U_{4,q}$。$t_{4,i}$ は層 i の 4 倍の項）も 14.1 ms を下回るときに戻せる。点の数の条件は、パネルの和で見る（上の「重なる層の和」の「戻り」）。予算の戻りの条件は、合計で見る（上の「入れ替わりを抑える」）。戻すのは、描いている計画の 1 フレームに 1 層である。条件がどれも成り立つ層のうち、層の $\hat{T}$ の小さい層（同じなら鍵の小さい層）を戻す。時間の和は計画で 1 つなので、同じフレームに 2 層を戻すと、どちらの条件も、もう一方を生の点に数えずに見たことになる（パネルの和が「1 つのパネルで 1 フレームに 1 層」とするのと同じ理由）
    - **4 倍をほかの計画にも掛ける理由**: 4 倍は、ビューの水準が替わるところで $\rho$ が 1〜4 倍に飛んでも入れ替わらないための条件である（上の「水準が替わるところ」）。図のプロットは別々のビューを持つが、上の「重なる層の和」のとおり、和に入る全部の層に 4 倍を掛ける。計画を分けても図と同じ形にするので、ほかの計画の値にも 4 倍を掛ける。そのために、計画は $U$ と $U_4$ の 2 つを書く
    - **1 tick の遅れ**: ほかの計画が今の tick にまだ描いていなければ、その計画の値は 1 つ前の tick の値である。先に描く計画は、後に描く計画のその tick の変化を、次の tick に読む。そのため、判定は 1 tick 遅れうる（Issue #661 の決定）。後に描く計画は、先に描いた計画の今の tick の値で決めるので、両方の計画の層が同じ tick に重くなっても、多くはその tick のうちに後の計画の層が替わる。古い値で替えた層は、戻りの条件で戻る。上の「予算の合計」の、タイルのバイトとほかの計画の要るバイトの 1 tick の遅れと同じ種類である
    - **待つヘッドレスの `Render`**（行 R3b4、Issue #710 の 2026-12-05 の決定 3）: 待つ `Render` の回は 1 つの tick の中の段で、キャッシュのフレームを進めない（上の「tick の数え方」、§8.4 の「tick の中の段」）。その間に描かないほかの計画の値は、ほかの計画が静かでなければ、どの回の和にも入る。そのため、どの回も同じ和で決め、最後の画像は回の数によらない（近くにほかの計画があれば、その値は入る）。行 R3b2 では、回ごとにフレームを進めたので、ほかの計画の値は最初の 2 回だけ和に入り、3 回目から入らず、最初の回に密度に替えた層が後の回で戻りえた（PR #689 のレビュー、2026-11-29）。戻すのは 1 回に 1 層なので、回の数の上限（上の「ヘッドレス」、Issue #688）に届いて戻った `Render` では、戻れる層のいくつかが密度のまま残りうる。上限は `Auto` の層を 1 つずつ戻す回を含むので、これが当てはまるのは、規則を変えたときなど、正当な回の数を超えて上限に届いたときだけである（`TickSumTests.WaitingRender_LaterRounds_CountNoOtherPlan`）
    - **倍率**: バックエンドの `GpuTimeScale`（tick の物に 1 つ、§8.4 の「倍率」）と、クロックを追う比（これも tick の物に 1 つ。上の「クロックを追う比」、行 R3b5）の積を、和の全体（固定の項と、ほかの計画の値を含む）に掛けてから比べる（上の「ほかの機械」）。同じキャッシュを使う計画は、どれも同じ倍率で同じ和を見る（行 R3b4、Issue #710 の 2026-12-05 の 2 回目の決定 2）。行 R3b2 では倍率がエンジンごとで、倍率の違うエンジンが 1 つのキャッシュを分け合うと、倍率の大きいエンジンの層が先に替わりえた（PR #676 のレビューは、それを設定の食い違いとしていた）
    - **計測**（Issue #661 の Result、2026-11-28）: NativeAOT の Release ビルド（試作のブランチ `spike/661-two-views` の 85d4efb、タグ `r3b2-two-views-measurement`）で、RTX 3060 Ti、1,920 × 1,080、ヘッドレスで測った。1 つの `D3D11Backend` に 1 つか 2 つの `PlotEngine` を置き、描画先はエンジンごと、毎 tick エンジン 0、1 の順に描き、tick は 16.7 ms ごとである。層はエンジンごとに 1 つで、`Draw = Points`、8e6 点、6 DIP、不透明度 0.6、全体表示を毎 tick 辺の 1/100 動かす（データは上の「重なる層の和」の計測と同じ形と seed。単独で 14.1 ms 未満の塊として σ 14 も加えた）。ウォームアップの 120 tick の後に 600 tick を、9 場面 × 3 巡（偶数の巡は逆の順）測った。GPU は P0（1,800〜1,950 MHz）、ほかのプロセスは 2.3〜12.1 コアを使い、確保は 0 B だった。2 つのフレームは GPU の上で重ならず、2 つ目のフレームは 1 つ目の終わりの 7〜8 µs 後に始まった

      | 場面 | $\hat{T}$（エンジン 0 / 1） | 和: 固定をエンジンごと | 和: 固定を tick に 1 回 | 測った tick の GPU p50 | 差: エンジンごと | 差: tick に 1 回 |
      | --- | --- | --- | --- | --- | --- | --- |
      | 一様 + 一様 | 9.86 / 9.84 | 19.71 | 18.15 | 17.52〜18.35 | −2.19〜−1.36 | −0.63〜+0.20 |
      | 塊 σ 10 + 塊 σ 10 | 14.66 / 14.74 | 29.40 | 27.84 | 27.87〜28.05 | −1.53〜−1.35 | +0.03〜+0.21 |
      | 一様 + 塊 σ 10 | 9.86 / 14.74 | 24.60 | 23.04 | 22.91〜22.93 | −1.98〜−1.57 | −0.42〜−0.01 |
      | 塊 σ 14 + 塊 σ 14 | 12.85 / 12.91 | 25.75 | 24.19 | 23.58〜23.76 | −2.47〜−2.00 | −0.91〜−0.44 |
      | 一様 + ほぼ空 | 9.86 / 1.56 | 11.43 | 9.87 | 8.56〜8.84 | −2.86〜−2.58 | −1.30〜−1.02 |

      - 時間はどれも ms で、差は測った p50 から和を引いた値である。固定の項を tick に 1 回数えた和は、ほぼ空のエンジンのない 4 つの組で −0.91〜+0.21 ms（Result の本文の −0.63〜+0.21 ms は、σ 14 の組を除く 3 つの組の値）、一様とほぼ空の組で −1.30〜−1.02 ms で合った。エンジンごとに数えると、4 つの組で 1.35〜2.47 ms、一様とほぼ空の組で 2.58〜2.86 ms 長く見積もる
      - 一様と一様、σ 14 の塊と σ 14 の塊は、どちらのエンジンも単独では 14.1 ms 未満で、tick は 16.7 ms を超えた（計画ごとに比べる形では、どちらも生の点のままになる）。tick の和では 18.15 ms と 24.19 ms で、後に描く計画の層が密度に替わる
      - ほぼ空のエンジンのフレームが足す GPU 時間は 0.18〜0.19 ms だった。残りの差は、単独の場面の式の誤差の和と、組のときの GPU のクロックの 3〜5 % の低さで説明でき、どれも当てはめの場面の外の誤差（RMS 1.52 ms）に入る
      - GPU が 1 tick に 16.7 ms を超えて働く組では、CPU は GPU を待ち、tick の CPU 時間の p50 も GPU とほぼ同じだった（上の「重なる層の和」の計測と同じ形）。待っていたのは、ドライバが CPU を約 64 回先の送りで止める `Flush` の中である（Issue #677 の Result）。Issue #677 の実装からは、tick の印を渡すエンジンが tick を飛ばし、待たない（§5.3 の「GPU の先行」、§7.1 の「tick を飛ばす」、§8.4 の「飛ばすもの」）
      - そのような組では、`D3D11FrameTimer` の問い合わせの輪（4 組）が済まないまま埋まり、フレームがほとんど測られなかった（製品の 4 組の輪で 600 tick 中 0、試作で 16 組にしても 0〜31）。直すのは、7 本目の計測の前の Issue #675 である
    - **実装**: キャッシュは、計画の項目（`ResidencyCache.SharingPlan`）に、$U$ と $U_4$ の 2 つを足す。予算（`PointBudget`）は、パネルごとに点の数の和を見た後、描いている計画の走査した全部の層と、ほかの計画の項目の値で、tick の和を見る。ほかの計画の項目は、要るバイトの合計と同じ 1 回の走査で読む。仕事は計画の数と層の数に比例し、点の数によらず、確保しない（不変条件 3）。Issue #680 で入れた。§9 の項目と `docs/benchmarks/r3b2-overlap-budget.md` の「1 つの GPU を分け合う計画: tick の時間の和」の記録は、計測の場面のコード（上の試作の場面から、試作のタイマーの差し込み口と 16 組の輪を除いたもの）と、実装した後の数を持つ（§9 の「1 つの GPU を分け合う計画」）
  - **機械の速さの倍率**（上の「ほかの機械」）: 予算はバイトで比べ、`GpuTimeScale` もクロックを追う比も掛けない。予算の合計と替える層は倍率によらない。時間の条件とパネルの和は、バックエンドの倍率（行 R3b5 からは、クロックを追う比との積。上の「クロックを追う比」）で見る。Issue #680 の実装からの tick の和も、バックエンドの倍率を、ほかの計画の値を含む全体に掛けて見る（上の「tick の時間の和」の「倍率」）。行 R3b4 から、倍率はバックエンドに 1 つで（§8.4 の「倍率」）、同じキャッシュを分け合う計画の倍率が違うことはない
  - **計画の登録と外し**: 計画は、作るとき（コンストラクタ）にキャッシュに登録し、`Dispose` で外す。図のプロットの計画は登録しない。自分のキャッシュを作る計画（バックエンドのない Core のテスト）も、自分のキャッシュに登録する。登録はキャッシュの計画の並びに 1 つ足し、外しは並びから取り除く。どちらもフレームの道の外である（計画を作り捨てるのは、仕様がプロットと図の間で替わるときと、レンダラーやエンジンを作り捨てるとき）。フレームの道は並びを読むだけで、確保しない（不変条件 3）。合計は並びを 1 度なめるので、仕事は計画の数に比例し、データの点の数によらない。並びを読むのはフレームの道で、書くのは計画の作成と破棄なので、どちらも同じスレッドで行う前提（上の、分け合う計画はどれも同じスレッドで描くこと）に頼る。前提が崩れる（別のスレッドで計画を作り捨てる）と、並びを読む途中で書き換わり、合計を誤るか、並びの読みが例外を投げる。キャッシュのほかの状態（場所の表、読みの場所の計画のスレッドの側）も同じ前提に頼り、壊れ方は同じ形である。バックエンドはスレッドを検査しない（§5.3）ので、キャッシュも検査せず、XML ドキュメントに書く。同じスレッドの中の再入（ある計画の `Render` の途中で、同じキャッシュの別の計画が描く）は、行 R3b4 から、tick の物の計画のフレームの始まりと終わりで分かり、後から始めた側の `Render` が `InvalidOperationException` を投げる（§8.4 の「計画のフレーム」、Issue #710 の 2026-12-05 の決定 2）。Debug のビルドだけの検査（Issue #671。PR #668 のレビューの後、Issue #664 の決定）は要らない。外した計画の値は、次の決めから合計に入らない。計画を捨てるときのページとタイルの扱い（`Release`・`Forget`、自分のキャッシュの切り離し）は、今のままである
  - **実装**（Issue #664）: キャッシュは、登録した計画ごとに 1 つの項目（`ResidencyCache.SharingPlan`。登録の番号、最後に入ったフレームの番号、最後の決めで生の点と決めた層の要るバイト。6 本目、Issue #674 から、生の点の `Auto` の層のバイトと `Points` の層のバイトを分けて持つ）を持つ。計画がフレームを始めるとき（`ResidencyCache.BeginFrame(SharingPlan)`）、項目のフレームの番号が今のフレームと同じなら次のフレームへ進め、項目にフレームの番号を書き、予算の並びを空にして、その計画の決めを始める（行 R3b2 の形。行 R3b4 からは、進めるかを tick の物が決める。§8.4 の「計画のフレーム」）。計画の項目は、フレームの番号を 0 から始める。キャッシュも 0 から始まるので、最初の計画の最初のフレームは、0 から 1 に進む。1 つのプロットの計画は、`Render` ごとに 1 度フレームに入る（記録しても、前のリストを描いても。リストがキャッシュの項目を描かず、走査する層もないプロットも入る）。前のリストを描く計画は、印を付け直してから走査を持ち越し、予算で決め、決めが前の記録と違う層があるときだけ記録し直す。記録し直すときは、同じフレームの決めを使い、決め直さない（図の変わらないプロットと同じ）。計画の番号は、並びが描いている計画の層だけを持つので、鍵に入らない（上の「同じ値のときの順」）。1 tick の送りの数（`ResidencyCache.BytesThisTick`）は、タイルの面とページを送る予定に入れたときに足す。送る前に手放したページの分も引かない（1 tick の送りが枠を超えないほうに寄せる）。送ったこと（`Sent`）でも戻さない。求めは、この数と、送るのを待つバイトの数（`BytesThisFrame`）の大きいほうで枠を見る（`ResidencyCache.Admits`）。計画の生の点のバイトは、フレームに入ったときではなく、そのフレームの決めのときに書く（決めの前に `Render` が例外を投げたら、前の決めの値が残る。PR #668 のレビュー）
    - 帰結: 待つヘッドレスの `Render` の最初の回も、ほかの計画の後なら、その計画の最後のフレームに加わる（上の「tick の数え方」）。そのフレームにほかの計画が使ったページとタイルは、その回の求めで追い出せない。ほかの計画のページだけで予算が満ちているときは、その回はページを描けず、次の `Render` が次のフレームで描く（`PointBudgetTests.SharedCache_PlotThatDoesNotChange_DrawsItsOwnPagesAgain`）。待ちの安全弁の、記録しない最後の回も、前のリストを描く回としてフレームに入る（行 R3b4 から、回は段なので、同じフレームに入ったままである）
- **形で分けた層**（決定 O6）: 行 R3f から送られた、1e7 点を 6 つの形に分けた層の全体表示は、ブロックと見えるブロックだけの描画で 16.7 ms に収まる。CPU 時間と GPU 時間の p95 の和は、一様な分布で 11.0〜11.6 ms、中央の塊で 14.6〜16.3 ms だった（掃引 3。行 R3f の記録は GPU 時間の p50 が 17.3〜18.0 ms）。NativeAOT のビルドで測り直すと、一様な分布で 12.47〜12.72 ms、中央の塊で 15.27〜15.31 ms だった（Issue #577、3 巡、ほかのプロセスが 0.87〜1.38 コアを使う機械で。`docs/benchmarks/r3b2-overlap-budget.md`。PR #582 のレビューの後に流し直した値）
- **確保**: ブロックの範囲の計算も、2 つの条件の判定も、ワーカーからページを受け取ることも、定常で確保しない（不変条件 3）。構造の大きさは §8.5 の 3 つの決まりに従う（Issue #711）。新しい目盛りのラベルが初めて出たフレームの 568 B は、整形のキャッシュ（§5.6）の新しい項目である。試作で、整形の各段階の前後のバイトを数えると、568 B はすべて項目を作る `new CacheEntry()` にあった（Issue #472 の 2026-11-14 の決定 D3。試作の d15d070、キャッシュは 52 項目で上限 8,192 の下）。Zero-Alloc の試験は、ラベルを先に整形しておく（行 I1a・I1c の形）

**試作の計測（行 R3b2）**（Issue #472）。どの掃引も、参照機（RTX 3060 Ti）、1,920 × 1,080、`benchmarks/HyperPlot.E2E` の JIT の Release（NativeAOT ではない）、直径 6 DIP、不透明度 0.6、フレームの間隔 16.7 ms、暖機 120 フレームの後の 600 フレームである。掃引 1〜3・5 は 3 巡で、2 巡目は逆の順に流した。同じ機械で、ほかのセッションの試験とビルドが動いていた。ほかのプロセスが使ったコアの数（論理プロセッサは 16）を、掃引ごとに書く。値はこの条件のもとのもので、要件 P-4 の判定は、行 R3b2 の実装が 1 本目と 7 本目に NativeAOT のビルドで測り直した（§9 の「要件 P-4」）。

| 掃引 | コミットと日時 | 場面 | プロセスの優先度 | ほかのプロセスのコア |
| --- | --- | --- | --- | --- |
| 1 ブロックの大きさ | c636786・4a175f5、2026-11-13 | 一様な 1e7 点の全体表示。部分は 1・2・8・64、ブロックは 2,048〜65,536 | 記録なし | 数は記録なし（別のセッションのビルドと試験が重なった） |
| 2 点の密度と、拡大 | a485d3f、2026-11-14 17:07〜17:28 | 画面に 2.5e6・1e7・4e7 点の全体表示（8 部分と 64 部分）。1.6e8 点の中央 1/16（8 部分）。試作の予算は 1 GB | 記録なし | 1.90〜14.88 |
| 3 重なりと丸めの向き | 3003c3a、2026-11-14 19:11〜19:16 | 1e7 点の一様と中央の塊。1 部分と 6 つの形、ブロック 4,096・8,192・32,768。見えるブロックだけを描く | High | 4.67〜15.51 |
| 4 1e9 点の読みとセルの表 | 91f779c、2026-11-14 19:18〜19:55 | 1e9 点（`float32` の x と y、メモリマップ、8 GB。写しは 12.00 GB の一時ファイル）の一様と塊。ブロック 32,768、試作の予算は 1 GiB、生の点の上限なし。読みは 3 回、セルの表は 3 巡 | High | 読み 11.67〜14.28、セルの表 7.43〜11.16 |
| 5 1 部分のブロック | 91f779c、2026-11-14 19:55〜20:03 | 1e7 点の一様と中央の塊の 1 部分（ブロック 4,096〜32,768）、中央の塊の 6 色の円（8,192）。見えるブロックだけを描く | High | 2.1〜7.1 |

- GPU 時間は、タイムスタンプの問い合わせの値である。掃引 1〜3 は点のパスだけの時間、掃引 5 はフレームの全体の時間を書いた
- GPU のクロック（`nvidia-smi`、1 秒ごと。規則の 200 ms より粗い）は、掃引 2・3 の 1e7 点と拡大の場面の計ったフレームの間、P0 の 1,815〜1,965 MHz だった。掃引 2 の画面に 4e7 点の場面は P0 の 1,725〜1,890 MHz、2.5e6 点の場面はほとんどが P3（885〜1,665 MHz）で、2.5e6 点の比較はクロックの揺れを含む。掃引 1 は、おもに 1,890〜1,920 MHz で、1 秒ごとの標本 1,040 のうち 158 が 1,665 MHz だった。掃引 4・5 のクロックは、Issue に書いていない
- **時間の取れたフレーム**（決定 D4）: 場面は `LastFrameTime`（最も新しい 1 つ）を 1 フレームに 1 回読むので、2 フレーム分の結果が 1 回の閉じでそろうと、古いほうを読まない。8 部分の場面では、ドライバが問い合わせの結果を次のフレームの送信の後まで「読める」にしないので、600 フレームのうち 505〜593 しか取れなかった（64 部分は 598〜600。試作の d15d070、ほかのプロセスは 12.81〜15.87 コア）。なぜ 8 部分でだけ遅れるのかは分けていない。製品のタイマーの不具合ではない（どのフレームの組も後の閉じで読まれ、輪が埋まったフレームは 0）。落ちたフレームを含む 600 フレームの p50 と、取れたフレームだけの p50 の差は、0.006 ms 以下だった。場面は今の形のままにし、計測の記録には、時間の取れたフレームの数を「600 フレームのうち n」と並べて書く
- 中央の塊の 1 部分は、GPU 時間が周期を超えるので、時間の取れたフレームは 600 のうち 38〜64 だけである（掃引 3・5）。掃引 3 では、フレームの間隔が 17.1〜17.3 ms に延びた。600 フレームが 10.3〜10.4 秒で終わったので、1 フレームの GPU の仕事の平均は 17.3 ms 以下で、取れたフレームの p50（18.4〜18.6 ms）より短い。取れたフレームが全体を代表するとは言えないが、平均で見ても p50 で見ても 16.7 ms を超える

**試作の計測（`Auto` の切り替えの式）**（Issue #552）。掃引の番号は、上の「試作の計測（行 R3b2）」の 1〜5 に続ける。どの掃引も、参照機（RTX 3060 Ti）、1,920 × 1,080、`benchmarks/HyperPlot.E2E` の JIT の Release（NativeAOT ではない）、不透明度 0.6、全体表示、フレームの間隔 16.7 ms、暖機 120 フレームの後の 600 フレーム、見えるブロックだけを描く形、プロセスの優先度 High で、3 巡（2 巡目は逆の順）である。ブロックは部分の数の規則どおりで、印は円である。同じ機械で、ほかのセッションの試験が動いていた。データは種 1 の乱数で作り、塊は正規分布で、σ はその広がり（データの単位）である。「入る」は、GPU のフレーム時間の p95 が 3 巡とも 16.7 ms 以下、「入らない」は 3 巡とも超える、「分かれた」は巡で違うことを指す。

| 掃引 | コミットと日時 | 場面 | 回 | ほかのプロセスのコア | GPU のクロック（計った区間の平均） |
| --- | --- | --- | --- | --- | --- |
| 6 重なりの量、ファセット、割合 f | 4f24f6c、2026-11-20 21:48〜22:18 | 1e7 点の 4・6・8 DIP の塊と一様、5e6 点と 2e7 点の 6 DIP、6 パネルのファセット、f = 0.25・0.5・1、1 DIP の 3 場面 | 109（うち 10 は場面を選ぶ下見） | 1.1〜15.9 | 6 DIP の塊の場面で 1,913〜1,923 MHz、P0 |
| 7 追加の 14 場面 | 4afbe0d、2026-11-20 22:30〜22:41 | 8 DIP の塊、10・12 DIP の一様（5e6・7.5e6・1e7 点）、7.5e6 点の塊、4 DIP の塊、2 部分と 8 部分 | 42 | 1.5〜15.3 | 1,859〜1,950 MHz |
| 8 式を決めた 41 場面 | 5106f35、2026-11-20 22:53〜23:23 | 掃引 6・7 の、画面に 1e7 点以下の 41 場面を、1 つの掃引で測り直した | 123 | 1.9〜15.2 | 1,858〜1,954 MHz |

- 結果のない実行は 0 回である（274 回）。試作のコードは、4f24f6c と 4afbe0d で同じで（掃引のスクリプトだけが違う）、5106f35 は出力を足しただけである。3 つのコミットは `spike/r3b2-split` にあり、4f24f6c と 5106f35 は push していない。ほかのプロセスが GPU を使っていたかは、記録していない
- 式の係数と境目は、掃引 8 の 123 回だけで決めた。当てはめたのは GPU のフレーム時間の p50 で、巡ごとの定数を入れた残差の RMS は 1.19 ms である
- **式は合否を分けきらない**: 合否の決まった 40 場面を 1 本の線で分ける式はなかった。当てはめの丸める前の係数では、入る場面の予測の最大（17.17 ms）が、入らない場面の予測の最小（14.14 ms）より 3.03 ms 大きい。最もよい線でも 2 場面を誤る（4 DIP の σ 6.5 と、8 DIP の σ 26）。直径か点の数か部分の族を 1 つ抜いて当てはめ、抜いた族を予測した誤差の RMS は、全体で 1.70 ms、最悪の族（12 DIP）で 3.49 ms だった。そのため、境目を安全な側（入らない場面の予測の最小）に置いた
- 16.7 ms から 1 ms 以内の場面は、測る回で合否が変わる。6 DIP の σ 14 と 4 DIP の σ 7 は、掃引 6・7 では巡で分かれ、掃引 8 では 3 巡とも入った
- 測っていないもの: 12 DIP を超える印、5e6 点より少ない点、大きさの不ぞろいな部分、正規分布と一様のほかの分布、不透明度 0.6 のほかの値、円のほかの形（当てはめに入れていない）、NativeAOT のビルド、ほかの GPU

**41 場面**（掃引 8。$\hat{T}$ の小さい順）。場面の名前は、`d` が直径（DIP）、`s` が塊の σ、`uniform` が一様、`n` が点の数（ないものは 1e7）、`p` が部分の数、`facet6` が 6 パネルである。「時間の取れたフレーム」は、600 フレームのうちの数（1 / 2 / 3 巡）である。$\hat{T}$ の欄は、当てはめの丸める前の係数の値で、§5.5.2 の式の丸めた係数で計算した値との差は、最大 0.0103 ms である（`d4-s6.5` は 14.138 ms）。「`Auto` の描き方」は、丸めた係数と境目 14.1 ms での描き方である。

| 場面 | 描いた点 | 部分 | ブロック | $\rho$（点/px） | $\hat{T}$（ms） | GPU p50（ms） | GPU p95（ms、1 / 2 / 3 巡） | 時間の取れたフレーム | 合否 | `Auto` の描き方 |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| d1-uniform | 10,000,000 | 1 | 32,768 | 9.49 | 7.53 | 7.05〜7.50 | 7.63 / 8.06 / 8.19 | 600 / 600 / 600 | 入る | 生の点 |
| d1-s10-p6 | 10,000,000 | 6 | 8,192 | 28.48 | 7.59 | 7.05〜7.50 | 7.64 / 7.97 / 8.17 | 600 / 600 / 600 | 入る | 生の点 |
| d1-s10 | 10,000,000 | 1 | 32,768 | 109.24 | 7.73 | 7.83〜8.14 | 8.22 / 8.62 / 8.86 | 600 / 600 / 600 | 入る | 生の点 |
| d6-n5e6-s8.49 | 5,000,000 | 1 | 32,768 | 68.73 | 9.38 | 8.29〜8.62 | 8.87 / 9.14 / 9.28 | 600 / 600 / 600 | 入る | 生の点 |
| d10-n5e6 | 5,000,000 | 1 | 32,768 | 5.92 | 9.57 | 9.69〜9.85 | 10.65 / 10.45 / 9.87 | 600 / 600 / 600 | 入る | 生の点 |
| d6-uniform-p8 | 10,000,000 | 8 | 4,096 | 2.76 | 10.01 | 9.73〜9.84 | 10.41 / 10.39 / 10.54 | 568 / 574 / 458 | 入る | 生の点 |
| d6-n5e6-s7 | 5,000,000 | 1 | 32,768 | 101.11 | 10.16 | 9.23〜9.81 | 9.92 / 10.37 / 10.34 | 600 / 600 / 600 | 入る | 生の点 |
| d6-n5e6-s6 | 5,000,000 | 1 | 32,768 | 137.62 | 10.88 | 10.38〜10.68 | 11.39 / 11.42 / 11.09 | 600 / 600 / 600 | 入る | 生の点 |
| d6-uniform | 10,000,000 | 1 | 32,768 | 9.58 | 11.68 | 10.79〜11.37 | 11.56 / 11.79 / 12.01 | 600 / 600 / 600 | 入る | 生の点 |
| d12-n5e6 | 5,000,000 | 1 | 32,768 | 5.92 | 11.72 | 12.38〜12.64 | 13.22 / 13.19 / 12.61 | 600 / 600 / 600 | 入る | 生の点 |
| d6-n5e6-s5 | 5,000,000 | 1 | 32,768 | 198.17 | 11.85 | 11.68〜11.92 | 13.04 / 12.70 / 12.85 | 600 / 600 / 600 | 入る | 生の点 |
| d6-uniform-facet6 | 10,000,000 | 1（6 パネル） | 32,768 | 12.03 | 12.09 | 11.07〜11.18 | 11.20 / 11.31 / 11.91 | 600 / 600 / 600 | 入る | 生の点 |
| d4-s9 | 10,000,000 | 1 | 32,768 | 118.07 | 12.60 | 13.14〜13.65 | 14.44 / 14.24 / 13.84 | 600 / 600 / 600 | 入る | 生の点 |
| d4-s8 | 10,000,000 | 1 | 32,768 | 149.44 | 13.11 | 14.32〜14.89 | 15.23 / 15.06 / 15.05 | 600 / 600 / 600 | 入る | 生の点 |
| d6-s10-p8 | 10,000,000 | 8 | 4,096 | 21.62 | 13.32 | 13.53〜13.93 | 14.20 / 14.63 / 14.44 | 569 / 551 / 515 | 入る | 生の点 |
| d4-s7.5 | 10,000,000 | 1 | 32,768 | 170.02 | 13.41 | 15.03〜15.63 | 15.81 / 15.93 / 15.79 | 595 / 597 / 598 | 入る | 生の点 |
| d6-n7.5e6-s10 | 7,500,000 | 1 | 32,768 | 83.62 | 13.66 | 12.75〜13.49 | 13.67 / 13.74 / 14.15 | 600 / 599 / 600 | 入る | 生の点 |
| d4-s7 | 10,000,000 | 1 | 32,768 | 195.18 | 13.75 | 15.54〜16.19 | 15.68 / 16.39 / 16.32 | 599 / 578 / 581 | 入る | 生の点 |
| d6-s10-p6 | 10,000,000 | 6 | 8,192 | 28.66 | 14.03 | 13.43〜13.74 | 14.21 / 14.56 / 14.22 | 600 / 600 / 600 | 入る | 生の点 |
| d4-s6.5 | 10,000,000 | 1 | 32,768 | 226.36 | 14.14 | 16.18〜16.82 | 16.93 / 17.00 / 16.88 | 565 / 548 / 518 | 入らない | 密度 |
| d10-n7.5e6 | 7,500,000 | 1 | 32,768 | 8.03 | 14.34 | 14.82〜15.32 | 15.64 / 15.65 / 14.97 | 600 / 599 / 600 | 入る | 密度 |
| d6-s18 | 9,994,240 | 1 | 32,768 | 33.92 | 14.48 | 13.35〜13.56 | 14.11 / 14.09 / 14.15 | 600 / 600 / 600 | 入る | 密度 |
| d6-n7.5e6-s8 | 7,500,000 | 1 | 32,768 | 112.54 | 14.63 | 14.93〜15.35 | 15.29 / 15.34 / 15.75 | 600 / 599 / 592 | 入る | 密度 |
| d8-uniform | 10,000,000 | 1 | 32,768 | 9.58 | 15.00 | 15.49〜16.11 | 16.56 / 16.39 / 15.61 | 550 / 595 / 598 | 入る | 密度 |
| d6-s16 | 10,000,000 | 1 | 32,768 | 42.93 | 15.19 | 13.97〜14.21 | 14.16 / 15.34 / 14.98 | 600 / 596 / 596 | 入る | 密度 |
| d8-s30 | 9,535,488 | 1 | 32,768 | 14.86 | 15.79 | 13.69〜14.02 | 14.59 / 14.43 / 13.81 | 599 / 600 / 600 | 入る | 密度 |
| d6-s14 | 10,000,000 | 1 | 32,768 | 56.07 | 16.07 | 15.41〜15.71 | 15.96 / 16.64 / 16.05 | 597 / 567 / 591 | 入る | 密度 |
| d6-s10-p2 | 10,000,000 | 2 | 16,384 | 61.63 | 16.40 | 16.82〜17.31 | 17.85 / 17.77 / 17.93 | 411 / 175 / 195 | 入らない | 密度 |
| d6-s13 | 10,000,000 | 1 | 32,768 | 65.03 | 16.60 | 15.67〜16.30 | 16.43 / 16.26 / 16.78 | 574 / 589 / 537 | 分かれた | 密度 |
| d6-s12.5 | 10,000,000 | 1 | 32,768 | 70.33 | 16.89 | 16.05〜16.42 | 18.25 / 18.25 / 17.12 | 544 / 567 / 519 | 入らない | 密度 |
| d8-s26 | 9,751,538 | 1 | 32,768 | 19.79 | 17.17 | 15.06〜15.40 | 15.21 / 15.84 / 15.20 | 600 / 594 / 600 | 入る | 密度 |
| d6-s12 | 10,000,000 | 1 | 32,768 | 76.31 | 17.20 | 16.92〜17.05 | 19.44 / 17.24 / 17.65 | 321 / 566 / 404 | 入らない | 密度 |
| d6-s11 | 10,000,000 | 1 | 32,768 | 90.82 | 17.91 | 17.83〜18.32 | 18.46 / 18.38 / 19.06 | 93 / 107 / 79 | 入らない | 密度 |
| d12-n7.5e6 | 7,500,000 | 1 | 32,768 | 8.03 | 17.98 | 19.23〜19.73 | 20.12 / 20.45 / 19.51 | 49 / 48 / 53 | 入らない | 密度 |
| d6-s10 | 10,000,000 | 1 | 32,768 | 109.89 | 18.74 | 19.03〜19.49 | 19.91 / 19.94 / 20.49 | 56 / 57 / 51 | 入らない | 密度 |
| d8-s22 | 9,918,000 | 1 | 32,768 | 27.63 | 18.87 | 16.90〜17.39 | 17.09 / 17.78 / 17.07 | 564 / 185 / 527 | 入らない | 密度 |
| d10-n1e7 | 10,000,000 | 1 | 32,768 | 9.58 | 19.27 | 20.84〜21.36 | 21.81 / 21.62 / 20.92 | 41 / 41 / 43 | 入らない | 密度 |
| d8-s20 | 9,994,240 | 1 | 32,768 | 33.44 | 19.92 | 17.85〜18.48 | 18.09 / 19.55 / 18.14 | 99 / 67 / 108 | 入らない | 密度 |
| d8-s18 | 9,994,240 | 1 | 32,768 | 33.91 | 19.99 | 18.79〜18.92 | 19.18 / 19.95 / 18.96 | 61 / 56 / 60 | 入らない | 密度 |
| d8-s16 | 10,000,000 | 1 | 32,768 | 42.92 | 21.25 | 19.60〜20.15 | 21.26 / 20.35 / 19.76 | 45 / 48 / 49 | 入らない | 密度 |
| d12-n1e7 | 10,000,000 | 1 | 32,768 | 9.58 | 24.49 | 26.55〜27.25 | 27.82 / 28.79 / 26.77 | 38 / 38 / 38 | 入らない | 密度 |

- 生の点のままの 19 場面は、どれも入る。密度になる 22 場面は、入らない 13、分かれた 1、入る 8 である（境目 14.1 ms と試作の丸めた係数で、41 場面を計算し直して数えた。製品の係数での数は、下の「製品の計測（`Auto` の切り替えの式）」にある）
- 生の点のままの 19 場面のうち、11 場面は帯の中（11.28 ms 以上、14.1 ms 未満。`d6-uniform` の 11.68 ms から `d6-s10-p6` の 14.03 ms まで）にあり、8 場面は帯の下にある。帯の中の場面は、密度から入ると密度のままになる。帯の下の 8 場面のうち 2 場面（`d6-n5e6-s7`、`d6-n5e6-s6`）も、$\rho$ を 4 倍にした予測が 14.1 ms 以上なので、密度から入ると密度のままになる。密度から入って生の点に戻るのは、残りの 6 場面である（上の「水準が替わるところ」）
- 入るのに密度になる 8 場面のうち 5 場面（d8-uniform、d6-s14、d6-n7.5e6-s8、d10-n7.5e6、d8-s26）は、p95 が 15.6 ms を超える巡があり、16.7 ms までの余りが 1.1 ms より小さい。残りの 3 場面（d6-s16、d6-s18、d8-s30）は、生の点で 13.8〜15.3 ms で描けるのに密度になる
- 4 DIP の 5 場面は、どれも実測の p50 が $\hat{T}$ より 0.5〜2.7 ms 長い。境目のすぐ上の d4-s6.5（14.138 ms）は、p95 が 16.88〜17.00 ms だった
- d6-uniform-p8 と d6-s10-p8 は、入る場面にしては時間の取れたフレームが少ない（458〜574）。上の「時間の取れたフレーム」の、8 部分でドライバが結果を遅らせる場面である

**一様な点**（掃引 8、GPU p95 の 3 巡の範囲、ms）。重なりのない場合に、直径ごとに入る点の数である。

| 直径（印の面積） | 5e6 点 | 7.5e6 点 | 1e7 点 |
| --- | --- | --- | --- |
| 6 DIP（28.3 px²） | 測っていない | 測っていない | 11.56〜12.01（入る） |
| 8 DIP（50.3 px²） | 測っていない | 測っていない | 15.61〜16.56（入る） |
| 10 DIP（78.5 px²） | 9.87〜10.65（入る） | 14.97〜15.65（入る） | 20.92〜21.81（入らない） |
| 12 DIP（113.1 px²） | 12.61〜13.22（入る） | 19.51〜20.45（入らない） | 26.77〜28.79（入らない） |

**部分の数**（掃引 8。1e7 点、6 DIP。中央の塊は σ 10）

| 場面 | ブロック | $\rho$（点/px） | GPU p95（ms、3 巡の範囲） | 合否 |
| --- | --- | --- | --- | --- |
| 塊、1 部分 | 32,768 | 109.89 | 19.91〜20.49 | 入らない |
| 塊、2 部分 | 16,384 | 61.63 | 17.77〜17.93 | 入らない |
| 塊、6 部分 | 8,192 | 28.66 | 14.21〜14.56 | 入る |
| 塊、8 部分 | 4,096 | 21.62 | 14.20〜14.63 | 入る |
| 一様、1 部分 | 32,768 | 9.58 | 11.56〜12.01 | 入る |
| 一様、8 部分 | 4,096 | 2.76 | 10.39〜10.54 | 入る |

- 部分の数が増えるほど塊は速いが、8 部分は 6 部分より速くない。部分はどれも同じ大きさである（行 i を部分 i mod p に入れた）。大きさの不ぞろいな部分は測っていない

**ファセット**（掃引 6。一様な 1e7 点、6 DIP、3 × 2 の 6 パネル、パネルは軸を共有し、各パネルは 1 部分）

| 場面 | ブロック | GPU p50（ms、3 巡の範囲） | GPU p95（ms、1 / 2 / 3 巡） | 時間の取れたフレーム |
| --- | --- | --- | --- | --- |
| 1 パネル（比べる相手） | 32,768 | 11.04〜11.07 | 11.69 / 11.65 / 11.63 | 600 / 600 / 600 |
| 6 パネル、パネルを部分の数に入れない | 32,768 | 11.22〜11.38 | 11.87 / 11.75 / 11.94 | 600 / 600 / 600 |
| 6 パネル、パネルを部分の数に入れた場合 | 8,192 | 13.04〜13.05 | 13.44 / 13.44 / 13.72 | 600 / 600 / 600 |

- パネルを部分の数に入れない形（Issue #472 の問い 6 の決定）で、16.7 ms に入る。同じ巡の p50 の比は、1 パネルに対して 1.02〜1.03 で、ブロック 8,192 は 32,768 に対して 1.15〜1.16（1.67〜1.82 ms 長い）。測ったのは一様だけで、塊をファセットで分けた場面と、パネルの中をさらに色で分けた場面は測っていない

**割合 f の描く側**（掃引 6。一様な 1e7 点、6 DIP、1 部分）。見えるブロックごとに 1 回の呼び出しで、ブロックの先頭の f だけを描いた。ページは全部の点を持ったままである。f = 1 では、153 回と 306 回の呼び出しで GPU p50 が変わらなかった（同じ巡の比 1.00〜1.03）。f = 0.5 の GPU p50 は 5.62〜6.19 ms だった。f = 0.25 は、フレームが軽くて GPU がクロックを下げ（2・3 巡目は 900〜1,035 MHz、P3〜P5）、3.43〜5.61 ms に散った。送る単位と、パンで f が変わったときの送り直しは、掃引 9 で測った（下の「試作の計測（`Points` の割合 f）」、Issue #567）

**製品の計測（`Auto` の切り替えの式）**（Issue #624）。上の「試作の計測（`Auto` の切り替えの式）」の掃引 8 の 41 場面を、製品の道（層の `Draw` を `Points` にして生の点で描く）で測り直し、試作が測っていない 3 場面を足した。条件は、参照機（RTX 3060 Ti）、1,920 × 1,080、`benchmarks/HyperPlot.E2E` の `points` の場面の NativeAOT の Release（`main` の `84da090` に場面の引数を足したもの、行 R3c2 の後のシェーダー）、不透明度 0.6、全体表示、フレームの間隔 16.7 ms、暖機 120 フレームの後の 600 フレーム、プロセスの優先度 High、3 巡（2 巡目は逆の順）で、2026-11-27 18:19〜18:53 に流した。データは種 1 の乱数で、場面の作りは試作と同じである（σ、部分の数、ファセットの 6 パネル）。ほかのプロセスは 1.5〜15.9 コアを使っていた。GPU のクロックは、標本の取れた 131 回のどれも、計った区間の中央が P0 の 1,860〜1,965 MHz だった（最後の 1 回は、`nvidia-smi` を止めたときに区間の標本が切れた）。132 回のどれにも結果があり、どの回も暖機の後の 600 フレームの確保は 0 B だった（数える前のガベージコレクションは入れていない）。記録は `docs/benchmarks/r3b2-overlap-budget.md` の「3 本目」にある

- **最大のビン**: 測った 600 フレームの後に、同じ層を `Auto` で置き直し、全部の部分のタイルが付くのを待ってから、台本の 1 周の 30 フレームごとの 10 の視野で、製品が読む値（画面内の点の数の上限の和、タイルの最大、常駐のセルからの見積もり）を読んだ。最大のビンと見積もりは、どの場面も 10 の視野で変わらなかった。画面内の点の数の上限は、データが視野の外にはみ出す塊（σ 12 以上）で視野ごとに最大 0.7 % 動くので、10 の視野の最大を使った。下の表の「画面内の点の数の上限」が $n_v$ の元、「ρ」がタイルの最大で、当てはめにはこの 2 つを使った（試作は描いた点の数を使った）
- **当てはめ**: 41 場面の 123 回の GPU p50 に、$a_r + b\,n_v + c\,n_v\,A\,\rho^p$ を、巡ごとの定数 $a_r$ を入れて最小二乗で当てはめ、$p$ は 0.10〜1.00 を 0.01 刻みで選んだ。$a$ は 3 つの巡の定数の平均である。当てはめの値は $a$ = 1.5625、$b$ = 6.1051、$c$ = 0.068974、$p$ = 0.37 で、残差の RMS は 1.06 ms（試作は 1.19 ms）である。式の係数は、これを 3 桁に丸めた値である。巡の定数は 1.593、1.629、1.465 ms だった
- **合否**: 入る 28 場面、入らない 12 場面、分かれた 1 場面（`d6-s12.5`）。試作で分かれた `d6-s13` は 3 巡とも入り、試作で入らなかった `d6-s12.5` は 1 巡だけ入った（16.7 ms から 1 ms 以内の場面は、測る回で合否が変わる）
- **境目**: 書いた桁の係数で、入らない場面と分かれた場面の予測の最小は `d4-s6.5` の 14.117 ms で、境目を 14.1 ms にした（上の「境目」）。入る場面の予測の最大は `d6-s13` の 16.81 ms で、入らない場面の最小より 2.70 ms 大きい（試作は 3.03 ms）。1 本の線で合否を分ける式は、製品の値でもない
- **標本の外の確かめ**: 1 つの族（直径 1・4・6・8・10・12 DIP、点の数 5e6・7.5e6・1e7、部分に分けた場面）を抜いて当てはめ（$p$ も選び直す）、抜いた族の GPU p50 を予測した誤差の RMS は、全体で 1.52 ms、族ごとに 0.63（1 DIP）〜2.81 ms（4 DIP）だった（試作は全体 1.70 ms、最悪は 12 DIP の 3.49 ms）。4 DIP と 12 DIP を抜くと、予測は 2.5〜2.7 ms 短くなる。当てはめに入れなかった 3 場面（下の表の「足した場面」）は、入らない 2 場面が境目を 3.9〜4.3 ms 上回って密度になり、入る 1 場面は境目を下回って生の点のままになる（上の「分かっている限界」）
- **試作の係数との比べ**: 試作の係数（1.95、5.46、0.0612、べき 0.40）を製品の値（同じ $n_v$ と $\rho$）に当てると、GPU p50 との差の RMS は 1.13 ms・平均 −0.28 ms で、境目 14.1 ms での描き方は 2 場面で変わる（`d6-s10-p6` が 14.03 ms で生の点、`d12-n2.5e6-s5` が 14.44 ms で密度）。入らない場面を生の点にする場面はない
- **描き方**: 生の点のままの 18 場面は、どれも入る。密度になる 23 場面は、入らない 12、分かれた 1、入る 10 である。入るのに密度になる 10 場面は、試作の 8 場面に `d6-s10-p6`（14.42 ms、GPU p95 14.06〜14.23 ms）と `d6-s13`（16.81 ms）が加わったものである
- 記録の前の走査は、この 132 回で p50 が 0.0051〜0.0318 ms、最大 0.339 ms だった（生の点で描く層。セルの走査と見積もりを含み、欠片は求めない）

| 場面 | 画面内の点の数の上限 | 部分 | ρ（タイル、点/px） | 見積もり（点/px） | $\hat{T}$（ms） | 見積もりの $\hat{T}$（ms） | 試作の式の $\hat{T}$（ms） | GPU p50（ms） | GPU p95（ms、1 / 2 / 3 巡） | 時間の取れたフレーム | 合否 | `Auto` の描き方 |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| d1-uniform | 10,000,000 | 1 | 9.58 | 5.57 | 7.80 | 7.77 | 7.53 | 7.23〜7.37 | 7.64 / 7.83 / 7.71 | 600 / 600 / 600 | 入る | 生の点 |
| d1-s10-p6 | 10,000,000 | 6 | 28.65 | 14.63 | 7.86 | 7.82 | 7.59 | 7.37〜7.50 | 7.84 / 7.71 / 7.70 | 600 / 600 / 600 | 入る | 生の点 |
| d1-s10 | 10,000,000 | 1 | 109.88 | 87.26 | 7.98 | 7.95 | 7.72 | 7.75〜8.01 | 8.44 / 8.23 / 8.20 | 600 / 600 / 600 | 入る | 生の点 |
| d6-n5e6-s8.49 | 5,000,000 | 1 | 68.72 | 59.31 | 9.28 | 9.03 | 9.38 | 8.31〜8.53 | 8.85 / 8.88 / 8.92 | 600 / 600 / 600 | 入る | 生の点 |
| d10-n5e6 | 5,000,000 | 1 | 5.92 | 2.74 | 9.85 | 8.55 | 9.57 | 9.98〜10.18 | 10.45 / 10.66 / 10.36 | 600 / 600 / 600 | 入る | 生の点 |
| d6-n5e6-s7 | 5,000,000 | 1 | 101.09 | 87.24 | 10.00 | 9.71 | 10.16 | 9.44〜9.50 | 9.76 / 9.87 / 9.86 | 600 / 600 / 600 | 入る | 生の点 |
| d6-uniform-p8 | 10,000,000 | 8 | 2.76 | 0.71 | 10.51 | 9.39 | 10.01 | 10.05〜10.22 | 10.49 / 10.40 / 10.49 | 541 / 573 / 572 | 入る | 生の点 |
| d6-n5e6-s6 | 5,000,000 | 1 | 137.60 | 118.75 | 10.65 | 10.33 | 10.88 | 10.38〜10.63 | 10.68 / 10.79 / 10.98 | 600 / 600 / 600 | 入る | 生の点 |
| d6-n5e6-s5 | 5,000,000 | 1 | 198.14 | 171.00 | 11.52 | 11.15 | 11.86 | 11.91〜11.98 | 12.72 / 12.83 / 12.71 | 600 / 600 / 600 | 入る | 生の点 |
| d12-n5e6 | 5,000,000 | 1 | 5.92 | 2.74 | 12.15 | 10.28 | 11.73 | 12.79〜12.86 | 13.06 / 13.15 / 13.12 | 600 / 600 / 600 | 入る | 生の点 |
| d6-uniform | 10,000,000 | 1 | 9.58 | 5.57 | 12.17 | 11.35 | 11.68 | 11.06〜11.21 | 11.45 / 11.47 / 11.49 | 600 / 600 / 600 | 入る | 生の点 |
| d6-uniform-facet6 | 10,000,000 | 1（6 パネル） | 12.03 | 5.80 | 12.57 | 11.41 | 12.09 | 11.36〜11.66 | 11.82 / 11.89 / 11.77 | 600 / 600 / 600 | 入る | 生の点 |
| d4-s9 | 10,000,000 | 1 | 118.10 | 107.73 | 12.74 | 12.57 | 12.60 | 13.64〜13.65 | 14.06 / 14.22 / 14.17 | 600 / 600 / 600 | 入る | 生の点 |
| d4-s8 | 10,000,000 | 1 | 149.48 | 136.34 | 13.20 | 13.01 | 13.11 | 14.84〜14.90 | 15.03 / 15.15 / 15.16 | 600 / 600 / 600 | 入る | 生の点 |
| d4-s7.5 | 10,000,000 | 1 | 170.07 | 155.13 | 13.47 | 13.28 | 13.41 | 15.51〜15.60 | 15.82 / 15.86 / 15.83 | 595 / 594 / 597 | 入る | 生の点 |
| d6-n7.5e6-s10 | 7,500,000 | 1 | 83.60 | 65.23 | 13.67 | 13.01 | 13.67 | 13.12〜13.18 | 13.64 / 13.58 / 13.66 | 600 / 600 / 600 | 入る | 生の点 |
| d6-s10-p8 | 10,000,000 | 8 | 21.61 | 11.01 | 13.75 | 12.41 | 13.33 | 14.03〜14.17 | 14.26 / 14.31 / 14.36 | 570 / 563 / 553 | 入る | 生の点 |
| d4-s7 | 10,000,000 | 1 | 195.23 | 178.08 | 13.77 | 13.57 | 13.75 | 16.12〜16.18 | 16.28 / 16.39 / 16.41 | 559 / 580 / 506 | 入る | 生の点 |
| d12-n2.5e6-s5（足した場面） | 2,500,000 | 1 | 104.83 | 86.54 | 14.00 | 13.25 | 14.44 | 10.39〜10.67 | 11.36 / 11.09 / 11.41 | 600 / 600 / 600 | 入る | 生の点 |
| d4-s6.5 | 10,000,000 | 1 | 226.43 | 206.53 | 14.12 | 13.90 | 14.14 | 16.74〜16.83 | 16.91 / 17.03 / 17.00 | 510 / 538 / 536 | 入らない | 密度（見積もりでは 生の点） |
| d6-s10-p6 | 10,000,000 | 6 | 28.65 | 14.63 | 14.42 | 12.94 | 14.03 | 13.87〜14.00 | 14.06 / 14.23 / 14.21 | 600 / 600 / 600 | 入る | 密度（見積もりでは 生の点） |
| d6-n7.5e6-s8 | 7,500,000 | 1 | 112.53 | 101.92 | 14.54 | 14.24 | 14.63 | 14.92〜15.11 | 15.27 / 15.40 / 15.33 | 600 / 600 / 600 | 入る | 密度 |
| d8-s30 | 8,516,667 | 1 | 14.86 | 9.70 | 14.78 | 13.61 | 14.31 | 13.89〜14.29 | 14.41 / 14.53 / 14.41 | 600 / 600 / 600 | 入る | 密度（見積もりでは 生の点） |
| d6-s18 | 9,953,765 | 1 | 33.91 | 26.93 | 14.79 | 14.21 | 14.44 | 13.47〜13.95 | 14.12 / 14.22 / 14.04 | 600 / 600 / 600 | 入る | 密度 |
| d10-n7.5e6 | 7,500,000 | 1 | 8.03 | 4.09 | 14.93 | 12.99 | 14.34 | 15.17〜15.47 | 15.53 / 15.67 / 15.58 | 600 / 597 / 600 | 入る | 密度（見積もりでは 生の点） |
| d6-s16 | 9,996,464 | 1 | 42.92 | 34.09 | 15.51 | 14.86 | 15.19 | 14.33〜14.66 | 14.76 / 14.91 / 14.84 | 600 / 600 / 600 | 入る | 密度 |
| d8-uniform | 10,000,000 | 1 | 9.58 | 5.57 | 15.67 | 14.22 | 15.00 | 15.87〜16.37 | 16.25 / 16.69 / 16.29 | 596 / 546 / 591 | 入る | 密度 |
| d6-s14 | 9,997,646 | 1 | 56.06 | 44.52 | 16.32 | 15.61 | 16.07 | 15.16〜15.62 | 15.73 / 16.02 / 15.77 | 599 / 592 / 599 | 入る | 密度 |
| d6-s10-p2 | 10,000,000 | 2 | 61.63 | 44.17 | 16.63 | 15.59 | 16.41 | 17.20〜17.56 | 18.03 / 18.17 / 17.98 | 160 / 107 / 247 | 入らない | 密度 |
| d8-s26 | 9,156,178 | 1 | 19.79 | 12.91 | 16.74 | 15.34 | 16.25 | 15.37〜15.80 | 15.96 / 16.07 / 15.83 | 590 / 556 / 599 | 入る | 密度 |
| d6-s13 | 9,999,893 | 1 | 65.02 | 51.63 | 16.81 | 16.06 | 16.60 | 16.06〜16.35 | 16.44 / 16.62 / 16.45 | 567 / 504 / 588 | 入る | 密度 |
| d6-s12.5 | 9,999,893 | 1 | 70.32 | 55.85 | 17.08 | 16.31 | 16.89 | 16.26〜16.69 | 16.85 / 16.99 / 16.67 | 527 / 518 / 568 | 分かれた | 密度 |
| d6-s12 | 9,999,957 | 1 | 76.30 | 60.60 | 17.37 | 16.58 | 17.21 | 16.54〜17.14 | 17.45 / 17.30 / 17.17 | 136 / 236 / 573 | 入らない | 密度 |
| d16-n5e6（足した場面） | 5,000,000 | 1 | 5.92 | 2.74 | 18.00 | 14.69 | 17.21 | 19.16〜19.54 | 20.13 / 19.79 / 19.88 | 48 / 56 / 52 | 入らない | 密度 |
| d6-s11 | 10,000,000 | 1 | 90.81 | 72.12 | 18.02 | 17.17 | 17.91 | 17.63〜18.06 | 18.40 / 18.40 / 18.23 | 80 / 88 / 119 | 入らない | 密度 |
| d6-s10-p6-uneven（足した場面） | 10,000,000 | 6（9 割が 1 つ） | 100.08 | 81.31 | 18.39 | 17.60 | 18.33 | 22.11〜22.37 | 23.10 / 22.45 / 22.82 | 39 / 39 / 37 | 入らない | 密度 |
| d6-s10 | 10,000,000 | 1 | 109.88 | 87.26 | 18.77 | 17.86 | 18.75 | 18.94〜19.21 | 19.90 / 19.85 / 19.49 | 52 / 50 / 59 | 入らない | 密度 |
| d12-n7.5e6 | 7,500,000 | 1 | 8.03 | 4.09 | 18.79 | 16.00 | 17.99 | 19.57〜19.84 | 20.15 / 20.32 / 20.32 | 45 / 45 / 49 | 入らない | 密度 |
| d8-s22 | 9,703,151 | 1 | 27.64 | 18.03 | 18.98 | 17.30 | 18.51 | 17.37〜17.57 | 17.82 / 17.95 / 17.84 | 129 / 146 / 187 | 入らない | 密度 |
| d8-s20 | 9,865,447 | 1 | 33.44 | 21.81 | 20.13 | 18.29 | 19.69 | 18.48〜18.51 | 18.93 / 18.94 / 18.95 | 68 / 61 / 77 | 入らない | 密度 |
| d10-n1e7 | 10,000,000 | 1 | 9.58 | 5.57 | 20.17 | 17.90 | 19.28 | 21.43〜21.57 | 21.96 / 21.96 / 22.03 | 40 / 39 / 40 | 入らない | 密度 |
| d8-s18 | 9,953,765 | 1 | 33.91 | 26.93 | 20.36 | 19.32 | 19.92 | 19.23〜19.52 | 20.03 / 20.04 / 19.80 | 48 / 48 / 53 | 入らない | 密度 |
| d8-s16 | 9,996,464 | 1 | 42.92 | 34.09 | 21.60 | 20.46 | 21.24 | 19.93〜20.35 | 20.69 / 20.65 / 20.56 | 44 / 44 / 44 | 入らない | 密度 |
| d12-n1e7 | 10,000,000 | 1 | 9.58 | 5.57 | 25.67 | 22.40 | 24.50 | 27.33〜27.41 | 27.96 / 28.40 / 27.83 | 37 / 37 / 38 | 入らない | 密度 |

**試作の計測（`Points` の割合 f）**（Issue #567）。掃引 9 である。試作 `spike/r3b2-split` の e6ccd60（push していない）、2026-11-21 00:55:08〜01:05:19、21 回で、結果のない回は 0 である。参照機（RTX 3060 Ti）、1,920 × 1,080、`benchmarks/HyperPlot.E2E` の JIT の Release（NativeAOT ではない）、プロセスの優先度 High、暖機 120 フレームの後の 600 フレーム、3 巡（2 巡目は逆の順）である。計測は 1 巡の掃引で終えた（試作の止める条件）。

- **場面**: 一様な 4.4e7 点（種 1）、1 部分、ブロック 32,768、直径 1 DIP、不透明度 0.6。全体表示で要るバイトは 528,000,000 B（503.5 MiB、672 ページ）、予算は 268,435,456 B（256 MiB）で、f は 0.5084 である
- **フレームの周期は 33.4 ms** である。16.7 ms で試した 1 回（先頭を置く形のパン）は、GPU 時間の p50 が 15.77 ms、p95 が 20.30 ms で、時間の取れたフレームは 600 のうち 447 だった。予算いっぱいの約 2.2e7 点は、1 DIP でも 16.7 ms に入らない。周期を延ばしたので、GPU はクロックを下げたまま（回の最後の約 22 秒の中央値で 780〜862 MHz、P0 と P3）で、GPU 時間の値は 16.7 ms と比べられない。形の間の比だけを読む
- ほかのプロセスは、回ごとに 2.47〜11.23 コアを使った（論理プロセッサは 16）。時間の取れたフレームは、600 のうち 578〜600 だった
- ページは、フレームのスレッドが読んで並べ替えた（試作にワーカーの読みはない）。下の CPU 時間は、その分を含む
- **外した回**: 2 巡目の「先頭（1/16）」の止まった視野の回（01:01:01〜01:01:29）は、同じ機械の別の計測（01:01:06〜01:01:26）と重なった。ほかのプロセスは 11.23 コア、クロックの中央値は 1,965 MHz で、ほかの回と条件が違う。表に ※ で載せ、比には使わない

| 形 | ページが持つもの | 予算 |
| --- | --- | --- |
| 丸ごと | 全部の点。ブロックごとに先頭の f だけを描く | 超えてよい |
| 丸ごと（予算の中） | 全部の点 | 超えない（行 R3a の追い出し） |
| 先頭（1/16） | 各ブロックの先頭の f。f は 1/16 刻みに切り下げる。f が変わったページは、同じ場所に作り直して送る | 超えない |
| 先頭（点まで） | 同じ。f を切り下げない | 超えない |

**止まった視野**（全体表示。視野は辺の 1/100 だけ動き、f は変わらない）

| 形 | 巡 | f | 常駐（MiB） | 描いた点（1 フレーム） | CPU p50 / p95（ms） | GPU p50 / p95（ms） | ほかのプロセスのコア |
| --- | --- | --- | --- | --- | --- | --- | --- |
| 丸ごと | 1 | 0.5000 | 503.5 | 22,000,000 | 0.90 / 1.48 | 31.18 / 32.87 | 4.30 |
| 丸ごと | 2 | 0.5000 | 503.5 | 22,000,000 | 0.89 / 1.27 | 31.02 / 32.20 | 5.02 |
| 丸ごと | 3 | 0.5000 | 503.5 | 22,000,000 | 0.85 / 1.14 | 31.07 / 31.90 | 3.78 |
| 先頭（1/16） | 1 | 0.5000 | 251.8 | 22,000,000 | 0.84 / 1.28 | 31.14 / 32.09 | 5.18 |
| 先頭（1/16） | 2 ※ | 0.5000 | 251.8 | 22,000,000 | 1.19 / 1.49 | 15.75 / 32.25 | 11.23 |
| 先頭（1/16） | 3 | 0.5000 | 251.8 | 22,000,000 | 0.90 / 1.25 | 31.11 / 32.25 | 5.53 |
| 先頭（点まで） | 1 | 0.5084 | 256.0 | 22,369,263 | 0.90 / 1.30 | 31.00 / 32.08 | 5.51 |
| 先頭（点まで） | 2 | 0.5084 | 256.0 | 22,369,263 | 0.83 / 1.11 | 31.07 / 32.18 | 4.58 |
| 先頭（点まで） | 3 | 0.5084 | 256.0 | 22,369,263 | 0.78 / 0.99 | 31.07 / 32.17 | 2.47 |
| 丸ごと（予算の中） | 1 | 0.5000 | 255.8 | 11,173,888 | 0.93 / 1.32 | 17.03 / 18.34 | 8.00 |
| 丸ごと（予算の中） | 2 | 0.5000 | 255.8 | 11,173,888 | 0.88 / 1.62 | 18.09 / 45.36 | 7.89 |
| 丸ごと（予算の中） | 3 | 0.5000 | 255.8 | 11,173,888 | 1.01 / 1.39 | 16.92 / 18.11 | 8.93 |

- 同じ巡の「先頭（1/16）÷ 丸ごと」は、1・3 巡目で、CPU p50 が 0.93 と 1.06、CPU p95 が 0.87 と 1.10、GPU p50 が 1.00 と 1.00、GPU p95 が 0.98 と 1.01 だった。描く時間に差は見えない
- 止まった視野では、どの形も送りは 0 B で、確保も 0 B だった
- 「丸ごと（予算の中）」は、341 ページで予算が埋まり、見える 1,343 ブロックのうち 661 が 600 フレームとも描かれず、暫定の印は 600 フレームとも立ったままだった
- 説明のついていない値: 「丸ごと（予算の中）」の 2 巡目の GPU p95 の 45.36 ms は、同じ形のほかの 2 回（18.34 と 18.11 ms）から離れている。理由は分けていない（この形は比に使っていない）

**パン**（300 フレームで 1 周。45 フレームで視野をデータの外へ動かし、105 フレーム止まり、45 フレームで戻し、105 フレーム止まる。データは視野の全部から約 2/5 になり、f は 0.5 から 1 へ上がって、0.5 へ下がる）

| 形 | 巡 | 常駐（MiB） | 動いているフレームの CPU p50 / p95（ms） | 止まって送っているフレームの CPU p50 / p95（ms） | 送り（MiB、1 周目・2 周目）f が上がる側 / 下がる側 | 1 フレームの送りの最大（MiB） | 送ったフレーム | パンの後、印が消えるまで（フレーム）上がる側 / 下がる側 |
| --- | --- | --- | --- | --- | --- | --- | --- | --- |
| 丸ごと | 1 | 503.5 | 0.83 / 1.21 | — | 0 / 0 | 0 | 0 | 1 / 1 |
| 丸ごと | 2 | 503.5 | 0.85 / 1.34 | — | 0 / 0 | 0 | 0 | 1 / 1 |
| 丸ごと | 3 | 503.5 | 0.76 / 1.08 | — | 0 / 0 | 0 | 0 | 1 / 1 |
| 先頭（1/16） | 1 | 251.8〜256.0 | 5.85 / 8.34 | 6.67 / 9.75 | 308・311 / 363・353 | 3.96 | 353 | 51 / 55 |
| 先頭（1/16） | 2 | 251.8〜256.0 | 6.16 / 9.21 | 7.42 / 11.12 | 308・311 / 363・353 | 3.96 | 353 | 51 / 55 |
| 先頭（1/16） | 3 | 251.8〜256.0 | 6.17 / 8.64 | 6.54 / 7.92 | 308・311 / 363・353 | 3.96 | 353 | 51 / 55 |
| 先頭（点まで） | 1 | 255.3〜256.0 | 5.83 / 7.80 | 6.81 / 9.42 | 323・323 / 371・363 | 3.99 | 364 | 51 / 57 |
| 先頭（点まで） | 2 | 255.3〜256.0 | 6.01 / 9.02 | 6.79 / 11.03 | 323・323 / 371・363 | 3.99 | 364 | 51 / 57 |
| 先頭（点まで） | 3 | 255.3〜256.0 | 6.33 / 8.90 | 6.61 / 10.36 | 323・323 / 371・363 | 3.99 | 364 | 51 / 57 |

- 「印が消えるまで」は、パンの最後のフレームから、見える全部のブロックが f の分を描いた最初のフレームまでの数である。送りとページの数は、巡によらず同じだった（場面が決まれば決まる）
- f が上がる側（先頭（1/16））: 終わりの状態（f = 1）が要るのは 230.5 MiB で、送ったのは 308〜311 MiB である（1.34 倍。途中の段で作り直した分）。印は、段が最初に上がったフレーム（パンの 15 フレーム目）から 81 フレーム立っていた
- f が下がる側: 新しく見えるページを送り、長いままのページは、空きが足りないときに短く作り直した。印は、パンの 7〜10 フレーム目に立ち、11 フレーム目に 1 度消え、12 フレーム目から 88 フレーム立っていた
- 600 フレームで、新しく送ったページは 1,699、長く作り直したページは 970、短く作り直したページは 70 だった（先頭（1/16））。「点まで」は 1,574・1,044・194 である
- 送っているフレームの CPU 時間（p50 5.8〜7.4 ms）は、「丸ごと」（0.76〜0.85 ms）の 7〜8 倍である。増えた分は、フレームのスレッドが 1 フレームに 4〜11 ページを読んで並べ替える時間である。読みをワーカーに移した後に、フレームのスレッドに残る分は測っていない。止まっていて送らないフレームの CPU p50 は、どの形も 0.57〜0.67 ms だった
- 1/16 刻みに切り下げても、点までにしても、送りと印の長さはほぼ同じだった（1/16 刻みのほうが、送りは 2〜5 % 少なく、下がる側の印は 2 フレーム短い）。45 フレームのパンでは、最後の送り直しが大半を占めるためである
- パンの GPU 時間は、形の間で比べない。先頭を置く形は、送り直しが済むまで少ない点を描くので、GPU p50 が低く出る（24.6〜29.3 ms。「丸ごと」は 30.7〜30.9 ms）
- 説明のついていない値: 「先頭（1/16）」の 1 巡目に、CPU 時間が 42.2 ms のフレームが 1 つあった（ほかの 2 巡の最大は 15.4 と 11.7 ms）。理由は分けていない

**測っていないもの**

- 等比の段と、段の境の帯（設計が決めた形そのもの）
- NativeAOT のビルド、6 DIP の印、16.7 ms の周期での 3 巡（試しの 1 回だけ）
- ワーカーが読む形での、フレームのスレッドの時間と、印が消えるまでのフレームの数
- 分けた層（複数の部分）、複数の `Points` の層、塊のデータ、密度タイルと予算を分け合う場面
- 拡大で f が変わる場面と、遅いパン（f が毎フレーム少しずつ変わり続ける場面）
- 送り直しで、増えた分だけを別のバッファで足す形
- GPU のメモリの実際の使用量（常駐は、キャッシュが数えたバイトである）
- 「丸ごと（予算の中）」のパン

**行 R3d1 のカテゴリの密度の合成**（Issue #499 の決定 3・4・5・9・10・11）

カテゴリの `ColorBy` で分けた層の密度は、行 R3b1 では部分ごとに順に重ねていた（上の「分けた層」）。行 R3d1 から、描く順によらない次の合成にする（`float32` の和の丸めの差を除く。下の「積み方」）。

- **式**（決定 3）: 画素ごとに、カテゴリ k のビンの数を c_k として、色は Σ c_k · color_k / Σ c_k、不透明度は Σ c_k を `DensityNorm` と合計の上端 m で写した t（行 R3b1 の 3 つの式）× `Opacity` である。color_k は部分の色（カテゴリのパレットの色）である。c_k は、行 R3b1 の「広さで正規化する」のとおり 1 物理画素の面積あたりにそろえてから足す。部分ごとに範囲が違い、選ぶ水準とビンの広さが部分ごとに違うためである。選んだ水準のタイル、祖先のタイル、葉の塗り、粗い密度のどれで描くビンも、同じく正規化した数を足す。Σ c_k = 0 の画素は透明である
- **datashader との対応**（v0.19.1、タグのコミット 40dd6f9fb07a03cefe46aaff3e458eb02f57d145。Grill の前に読んだ行で、Issue #499 の「原典の調べ」に書いた。Vaex・plotly・HoloViews の合成は読んでいない）: カテゴリごとの集計は `by(cat_column, reduction=count())`（`datashader/reductions.py` 696〜823 行。集計の配列は (高さ, 幅, カテゴリの数)、789〜792 行）で、点はカテゴリの番号の面に足す（`datashader/compiler.py` 379〜389 行）。色は `_colorize`（`datashader/transfer_functions/__init__.py` 359〜463 行）の `rgb_sum = color_data @ RGB` と `(rgb_sum / color_total).astype(np.uint8)`（418〜430 行）で、不透明度は合計から求める（444〜446 行）。同じなのは、色を数で重み付けした平均にすることと、不透明度を合計から求めることである。違うのは 3 つで、HyperPlot の写し方は `DensityNorm` の 3 つ（datashader の既定は `how='eq_hist'`、616〜618 行。eq_hist は行 R3b1 で入れなかった）、下端は 0（datashader の `_interpolate_alpha` は 0 でない合計の最小を引く、477〜530 行）、薄い所の下限はない（下の決定 10。datashader の既定は `min_alpha=40`）
- **色の空間**（決定 5）: 平均は sRGB の値のまま取る。描画先は `B8G8R8A8_UNORM` で、`_SRGB` のビューを使わず sRGB の値をそのまま合成する（§5.3）。datashader も sRGB の 8 ビットの値で平均する（`_colorize` の 425〜430 行）
- **積み方**（決定 9）: 描画先と同じ大きさの `R32G32B32A32_FLOAT` の画面外のターゲットに、部分ごとの密度のビンを `ONE`・`ONE` の加算で描き、Σ c·r、Σ c·g、Σ c·b、Σ c を足す。最後に、パネルに四角を 1 つ描いて 1 回解く: 色と t を上の式で求め、前乗算した色を描画先に `ONE`・`INV_SRC_ALPHA` で合成し、ターゲットに 0 を書いて次に備える（折れ線の覆う割合の中間テクスチャと同じ前例、§5.3）。ターゲットは 1,920 × 1,080 で 1,920 × 1,080 × 16 B = 33,177,600 B（33.2 MB）、3,840 × 2,160 で 132,710,400 B（132.7 MB）である。描画先への加算は投入の順に従うので、同じ順で描けば WARP で同じ画素になる（決定 9 が引いた D3D11.3 の仕様 §4.2）。部分の順が違うと、同じ画素になるとは限らない。`float32` の足し算は結合則を満たさないので、和の下位のビットが変わりうる。画素ごとに足す項は部分の数 K 個までの正の数なので、足し算 1 回の丸めを 1 ULP（相対で 2^-23）までとしても、和の相対の差は (K − 1) · 2^-23 以下で、K = 256 でも 255 × 2^-23 ≈ 3.0 × 10^-5 である。解く段の色（和の比）の差はその 2 倍ほど、t の差は、`Linear` で t の相対の差がそのまま、`Cbrt` でその 1/3、`Log` でも和の相対の差以下（Σ ≤ m なら Σ / ((1 + Σ) ln(1 + m)) ≤ 1）で、どれも 1/255 ≈ 3.9 × 10^-3 より 2 桁小さい。描画先へは 1 回だけ 8 ビットに丸めて書くので、この差は丸めの境で 1 段の差になりうるが、2 段にはならない。そのため、部分の順によらないのは、1 チャネルで 1/255 以内である（PR #519 のレビュー、Issue #499 の決定 20）。ターゲットは、カテゴリの密度を初めて描くときに描画先ごとに作り、喪失の後は折れ線の中間テクスチャと同じく作り直す（不変条件 10）。定常のフレームでは確保しない（不変条件 3）
- **合計の上端 m**: 層の全部の部分で共通、パネルごとに決める（行 R3b1 の「濃さの上端 m」と同じ範囲）。求め方は、**GPU で画面の中の合計の最大を縮約する**（Issue #517 の計測、`docs/benchmarks/r3d1-category-density.md`）。加算が済んだ中間テクスチャのパネルの範囲を compute shader（`DensityLargest.hlsl`）が 1 回読み、Σ c_k の最大を 4 B のバッファに書き、解く段が同じフレームの中で読む。CPU には読み戻さないので、フレームの遅れはない。画面の外のビンは数えない。Σ c_k の最大そのものなので、上の「同じ色の部分」の 2/255 以内が、部分の数と重なり方によらず成り立つ。部分の上端の和は、部分の濃い所が重ならないと m が大きすぎて薄くなり、部分の上端の最大は、部分が重なると m が小さすぎて飽和する。部分に分けない層の m は、行 R3b1 のまま CPU がブロックの最大から求める
- **部分の色の不透明度と、`ShapeBy` だけの層の `DensityMap`**（Issue #499 の決定 27・28）: 上の式には部分の色の不透明度がないので、解く段の不透明度に、部分の色のうち最も大きい不透明度を掛ける。`ShapeBy` だけで分けた層は `DensityMap` を持てて、合計の t の位置で写像の表を引いた色で描く（1 つの密度を写像で描くのと同じ）。選択の強調で薄くする倍率は、解く段で 1 回だけ掛ける。暫定のフレームで、密度を描く部分と、索引ができて生の点を描く部分が混ざるときは、生の点を部分の順に先に描き、解いた密度をその上に重ねる（解く段は層の最後に 1 回だけなので）。確定した層では、部分はみな同じ描き方になる
- **薄い所の下限**（決定 10）: datashader の `min_alpha` に当たる下限は入れない。行 R3b1 の Issue #462 の決定 21・22（t = 0 で透明から連続に濃くなる）のままで、単色の密度とカテゴリの密度で濃さの写し方が同じになる
- **同じ色の部分**（決定 11）: 層の `Color` を指定して `ShapeBy` だけで分けた層のように、部分がみな同じ色なら、上の式は「部分を足した 1 つの密度」と同じ絵になる。特別な道は作らない。画素まで同じになるのは、部分の範囲が同じで、ビンの格子が 1 つの密度と重なるときである（範囲が違えば、部分ごとにビンの位置と広さが違う）。そのときも、1 つの密度は画像の命令が t を色の表の添字 i = ⌊t · 256⌋ で引く（行 R3b1）のに対し、合成は t をそのまま使う。層の色の表（`DensityDrawing.Ramp`）の不透明度は、`ColorMap` が (v · 255) を切り捨てて 8 ビットにするので、i / 255 か (i − 1) / 255 である（i = 1〜254 のうち 24 個、33・37・41 など、で i − 1 になる）。|i / 255 − t| < 1/256 なので、描画先に書く前の値の差は 1/256 + 1/255 未満、つまり 2/255 未満である。和の丸めの差（上の「積み方」）が 1/255 − 1/256 ≈ 1.5 × 10^-5 より小さければ（部分が 3 つなら (3 − 1) · 2^-23 ≈ 2.4 × 10^-7）、8 ビットに丸めた差は 1 チャネルで 2/255 以内である（PR #519 のレビューへの答えで確かめた、Issue #499 の決定 20 とその訂正）
- **`DensityMap`**（決定 4）: カテゴリの `ColorBy` で分けた層は `DensityMap` を取らず、コンパイルの検査で層の番号を書いた `ArgumentException` にする（§4.8）。写像で描くと、どの部分も同じ写像の色になり、カテゴリの区別が消えるためである（行 R3b1 の実装、`IndexedPointPlan` の `point.DensityMap ?? _ramp`）。datashader も、カテゴリの 3D の集計には `cmap` を使わない（`transfer_functions/__init__.py` 624〜645 行）
- **持ち方**: 行 R3d1 は、今の部分ごとの索引と密度タイル（行 R3b1）の上で合成する。行 R3d3 で層をパネルごとの 1 つの索引で描くようになった後の、カテゴリごとの密度の持ち方（疎なタイル、K チャネル、部分ごとの索引）は、合成の GPU 時間とメモリと一緒に試作で決める。カテゴリごとのタイルは要件 P-8 の 10 % に入れる（決定 15、§3.4）
- 凡例は行 R3b1 のまま（層の行の見本と、カテゴリの凡例）

**行 R3d2 のエンコードの列**（Issue #499 の決定 6・8・15・29〜35・38〜43）

- **エンコードの写し**（決定 15・29）: 索引は x、y、元の位置だけを持つ（§3.4）。点ごとの色と大きさ（数の `ColorBy`、`SizeBy`。行 R3d3 からはカテゴリの `ColorBy` と `ShapeBy` も）は、写しの順に並べた 1 点 4 B の別の派生データにする（`PointEncodings`）。索引に入らなかった点（変換した値が有限でない点）は、写しと同じく入らない。要件 P-8 の写しの例外で、置き場所は索引の写しと同じである（§3.4 の「エンコードの写し」）
- **作る時期**（決定 29）: 密度タイルまで揃った索引のスナップショット 1 つに対して、確定の後に、索引と同じワーカーのプールの別の仕事で作る。写しの 16,384 点ずつ、元の位置を読み、色と大きさの列をその位置で引き、スケールで写して 4 B に詰める。索引の書き込みの段では作らない。そこで作ると、色を変えるだけで索引を作り直すか、どのみち確定の後のパスが要るためである。エンコードを持たない層の索引は、時間もメモリも変わらない。x か y が変わって索引が作り直されたら、新しいスナップショットに新しいエンコードを作る
- **作り直し**（決定 29）: 列の版か、スケール（domain・変換・`Mid`・大きさの範囲。`SetMap` で渡す）が変わったら、このパスと下の平均の色のタイルだけをやり直す。索引は作り直さない。パスの途中で変わったら、終わった後にもう 1 度作る。作り直す間は前のスナップショットを貸し、`IsProvisional` が真になる。前のスナップショットの 4 B の写しは、誰も借りなくなったら次の作り直しに使い回す。取っておく写しは 1 つまでで、値もスケールも変わらない層は持たない
- **公開**: 4 B の写し、直径の 2 乗の平均、平均の色のタイルを、全部できてから 1 度に公開する。色の付いた点だけが先に出て、密度に替わると 1 色に戻る、という途中の絵を作らないためである。最初の公開までは、層の 1 つの色と 1 つの大きさで描き、暫定とする。ヘッドレスの描画は公開を待つ（決定 30）
- **計画の中の寿命**: エンコードは部分の計画（`IndexedPointPlan`）が索引と並べて持ち、確定のスナップショットを受け取ったときに作り始め、計画を捨てるときに返す。スケールは毎フレーム比べ、変わったときだけ `SetMap` で渡す
  - **x か y が変わったとき**: 新しい確定のスナップショットは、そのエンコードができるまで待たせ、それまでは前の索引と前のエンコードの組で描く（暫定）。先に索引だけを替えると、色と大きさの付いた絵が、いったん 1 色に戻るためである
  - **伸びる表**（行 C4a）: 行が増えると層を作り直す。新しい層は、エンコードができ、番号のページか平均の色の面まで届いてから、前の層と入れ替える（§4.8 の「伸びる表」）。新しい層のエンコードは、入れ替えるまでのスケールで作る
    - **残っている抜け**（決定 43、Issue #876 で直す）: domain を列から学ぶスケールで、増えた行が domain を広げると、入れ替えた後にエンコードを作り直し、新しい番号のページが届くまで点が抜ける。1e6 点に 2 フレームごとに 2,000 行を足し、範囲が広がり続ける試験のデータでは、生の点の 6 回の入れ替えの 197 フレームのうち 17 フレームで、点の一部か全部が抜けた（密度は 131 フレームで 0）。範囲を指定したスケールと、増えた行が範囲を広げないときは抜けない。決定 42 はこの抜けを許さない
  - **利用者が domain を変えたとき**（決定 42）: 新しいエンコードが公開されると、点は、新しい番号のページが届いたものから描く。1e7 点の番号は 40 MB で、点のページが常駐していれば 4 MB ずつ 10 フレームで届く。その間、まだ届かないページの点は描かず、暫定の印を立てる。前の番号のページを全部届くまで残す形は、予算の中に番号のページが 2 組要るので採らない
  - **残っている抜け: 列の値を変えたとき**（決定 45、Issue #883 で直す）: 色か大きさの列の値を変えて `Invalidate` したときも、新しい番号のページが届くまで生の点が抜ける。1 要素を 1 回変えると、393,216 点で 1 フレーム、1,572,864 点で 5 フレーム抜けた。毎フレーム変え続けると、60 フレームのうち約 50 と約 58 で抜けた（`NullBackend`、16 ms ごとに 1 フレーム。数はワーカーの進みで動く）。決定 45 は、スケールが同じなら、新しい番号のページが全部届くまで前の番号で描き続け、届いたら一度に替える
- **4 B の割り当て**（決定 33）: ビット 0〜7 が色の番号、8 が境の印、9〜15 が形（行 R3d3 まで 0）、16〜31 が大きさである
  - **色の番号**は、CPU が `Reverse` をかける前の位置 t（§4.2 の sequential と diverging）から求めた、256 色の表の添字（`ColorMap.Map` の ⌊t · 256⌋、範囲の外は端）である。t そのものは詰めない。量子化した t から求めた添字は、試作 #517 で 1e7 個の乱数の点のうち 8,179 個が CPU とずれた
  - **境の印**は、`Reverse` の添字のためにある。CPU は ⌊(1 − t) · 256⌋ を引き、これは表を逆に並べた 255 − i とほとんどの t で同じだが、t · 256 が整数になる境の値では 1 大きい。印は「CPU の逆の添字が 255 − i でない」を作るときに確かめて立てるので、1 − t の丸めで境に乗る t でも合う。シェーダは、`Reverse` なら 255 − i に印を足す。写像・パレット・`Reverse` の変更は表と定数だけで済み、写しを作り直さない
  - **大きさ**は、直径に線形な 1〜65,535 で、大きさのスケールの範囲の下端が 1、上端が 65,535 である。0 は「描かない」を表す。範囲 2〜512 DIP でも 1 段は 0.0078 DIP である。`SizeBy` のない層は、描く点が全部 1 になる
- **欠けた値**: 色か大きさの値が、CPU の道で描かれない点（NaN、±∞、変換で有限にならない値、幅のない domain の値そのもの）は、4 B の全部を 0 にする。頂点シェーダが捨てる
- **シェーダ**: 頂点シェーダが、色の番号を（`Reverse` なら上の印で補って）決め、直径を範囲の両端の間で求める。色は頂点シェーダが色の表のテクスチャ（§5.1）を 1 度だけ引き、層の不透明度を掛けて前乗算し、点ごとの定数としてピクセルシェーダへ渡す。色の列のない層は、層の色を同じ所に入れる。色を持たない層のシェーダ（行 R3a・R3f）は変えない
- **直径の 2 乗の平均**（決定 34）: 同じパスで、描く点の直径（DIP）の 2 乗の平均を求める。印の面積の予測に使う（上の「印の重なり」の式の $A$）
- **ワーカーの数によらない**: 和は、点の範囲を 8 つに分けたグループごとに順に足し、グループの順に合わせる。同じ入力からは、ワーカーの数によらず同じバイトになる
- **数の色の層の密度**（決定 8）: datashader の `mean`（`datashader/reductions.py` 1280〜1297 行。和と数を集計して `sums / counts`）と同じく、色はビンの値の平均（和 ÷ 数）を色のスケールで写した色、不透明度はビンの数を `DensityNorm` と上端 m で写した t × `Opacity` である（行 R3b1）。描かない点は、和にも数にも入れない。平均は列の値の平均で、変換はその後にかける（log の色のスケールでも、値の算術平均を写す）
  - **描き方**: ビンごとに、数は密度タイルの 256 × 256、色は平均のタイルの 128 × 128 から取り、画素では数の t と、番号の色の表の色を掛ける（§5.1 の「平均の色の面」）。平均のタイルのない水準のセルは、平均のある最も近い祖先のビンの色で描く。根のタイルは必ずあるので（下の「上限」）、この層に葉の塗りはない。タイルのない疎なセルは、祖先のタイルのビンで描く。エンコードができる前の密度（索引ができる前の粗い密度も）は、層の 1 つの色で描き、暫定とする
  - **描かない点がある層**: タイルの数は描く点だけを、平均のタイルのビン（2 × 2）ごとに持つ（決定 32）。その中の 4 つのビンには、描く点の数を、密度タイルの数の比で分ける。描く点が 2 × 2 の中で偏っていれば、4 つのビンの数は本当の数と違うが、4 つの和は正しい
  - **`SizeBy` だけの層で、大きさが欠けた点があるとき**（決定 39）: 色の列がなくても、描く点の数だけを持つ同じ形のタイル（和を 0 とする）を作り、層の 1 つの色の密度を、描く点の数で塗る。要件 P-8 の割合は x と y で数え、表・密度タイル・この数のタイルの合計を 10 % に収める。収まらない水準は上の 2 つと同じく祖先のビンの比で描く。欠けた大きさがなければ、タイルは作らず密度タイルの数を使う
  - **`DensityMap` を持つ層**（決定 40）: 数の列の `ColorBy` があっても、`DensityMap` を指定したら、描く点の数をその写像で塗る。利用者が密度の写像を名指ししたからである
  - **`ShapeBy` で分けた層**: 部分ごとのビンの数 × 平均の色を中間テクスチャに足し、行 R3d1 の式で解く。色は部分のビンの平均の色の、数の重み付きの平均になる（1 つの層の「値の平均を写した色」とは、写像が直線でない所で違う）
- **平均の色のタイル**（決定 31・32、`MeanTiles`）: 密度タイルを持つセルごとに、値の和を縦横半分の解像度（128 × 128、密度タイルの 2 × 2 ビンに 1 つ）で持つ
  - **和**は `float32` で、描く点の値の範囲の真ん中を引き、範囲の半分で割った −1〜1 の値を足す。時刻のように 0 から遠い値でも差が残り、大きな `double` でも和があふれない。平均は、真ん中 + 範囲の半分 × 和 ÷ 数で戻す。描かない点（log のスケールが写せない欠測の印など）は範囲に入れない。描く点に極端な外れ値があれば、範囲が広がり、`float32` の分だけほかのビンの平均の細かさが落ちる
  - **数**は、全部の点を描くなら密度タイルの 2 × 2 ビンの和で、別には持たない。描かない点が 1 つでもあれば、描く点の数を、いちばん大きいビンが入る幅（1・2・4・8 B）でタイルに足す
  - **水準の間の一致**: 親のタイルの象限は、子にタイルがあれば、子の持つ `float32` の和を 2 × 2 ずつ足して 1 度丸めたものである。子にタイルがなければ写しの点を読む。密度タイルの数と同じ作り方（§3.4 の「密度タイル」）で、水準を替えても平均が食い違わない
  - **上限**: 表・密度タイル・平均の色のタイルの合計を、元データの 10 % に収める。元データは x・y・色の列で数える（要件 P-8）。水準 0 から順に、作る前に分かる大きさの上限で足していき、入らない水準から下を作らない。作らなかった最初の水準は `StoppedLevel` で分かる。根のタイルだけは、上限を超えても必ず作る（決定 41）。根がないと、色も描く点の数も、どのビンにも出せないからである。根のタイルは 65,552 B に、描かない点があれば数の分（65,536 B まで）を足した大きさで、`float` の 3 列の 131,073 行（1.6 MB）の 4〜8 % に当たり、密度タイルと合わせて 10 % を超えるのは行の少ない層だけである
- **GPU のバッファ**（決定 6）: エンコードの列を持つ層だけが、常駐の点（12 B）とは別に、1 点 4 B のバッファを持つ。ページは常駐の点と同じ単位（写しの 65,536 点、262,144 B）で、同じページの番号で引く。常駐の点の形は変えないので、エンコードの列のない層の常駐と、要件 P-4 の計測（行 R3a）は変わらない。予算（256 MB）と 1 フレームの送り（4 MB）は、常駐の点のページと分け合う。エンコードのある層は 1 点 16 B で、ページの組は 1,048,576 B、1 フレームに 4 組を送る。1e7 点は 153 組で 160 MB、全部が常駐するまで ⌈153 / 4⌉ = 39 フレームほどかかる（12 B の層は 153 ページで 120 MB、⌈153 / 5⌉ = 31 フレーム）。点のページはエンコードより先に送り始めるので、計測では 42〜44 フレームだった（`docs/benchmarks/r3d2-encoding.md`）。予算に入る点は 268,435,456 B / 16 B = 16,777,216 点（約 1,680 万点）になる
- **ヒットテストと強調**: 生の点の層は、点の直径の半分に半径を足した中で、いちばん近い点を答える。描かない点は答えない（CPU の道と同じ、§6.3）。密度は、描いたビンの描く点の数を `Count` に、数の色の層では、塗った色の平均（平均のタイルのビン、2 × 2 の値の平均）を `MeanValue` に入れる。描かない点がある層のビンは、平均のタイルのビン（2 × 2）である。強調は生の点も密度も行 R3c と同じ形で薄くする。凡例は行 R3f・G7c のカラーバーと大きさの見本のまま
- **要件 P-4**（決定 35）: 1e7 点、直径 2〜12 DIP の全体表示は、試作 #517 で GPU 時間の p95 が 17.5〜19.6 ms だった。P-4 は `Auto` の描き方に当て、この場面は予測が上限を超えて密度に替わる。`Points` を指定した層は 16.7 ms を超えることがある

**行 R3d3 の 1 つの索引と保管庫**（Issue #499 の決定 12・13・14・15・23）

- **エンコードに詰める**（決定 12）: 行 R3d2 の層ごとの 4 B のバッファに、層のエンコード（色のカテゴリの番号、形のカテゴリ、大きさ）を詰める。カテゴリの `ColorBy` と `ShapeBy` は部分に分けず、1 つの索引で描く。部分ごとに頂点シェーダを通すと、頂点の仕事がカテゴリの数倍になるためである。1e7 点は 160 MB で、全部が常駐するまで約 39 フレーム（行 R3a の 12 B の層は 31 フレーム）。数の色の層の割り当ては、行 R3d2 が決めた（上の「4 B の割り当て」）。カテゴリの番号（最大 256 と欠けた値）は 8 bit に入らないので、カテゴリの層の割り当ては行 R3d3 で決める
- **部分**（決定 14）: 索引の道の部分はファセットのパネルだけになる。部分の上限 64（`MaxIndexedParts`）はなくし、パネルの上限 256（§4.5）だけが残る。索引は点の数によらず水準 0〜8 の点の数（699,048 B）を持つので、確定のスナップショットの公開で捨てる（§3.4 の「粗い点の数を捨てる」）。256 パネルの構築の時間が要件 P-15 に入るかは試作で測る
- カテゴリで部分に分けないので、カテゴリの部分ごとに行を集めた列（1e9 点の `float` の x, y で 8 GB）は作らない（決定 15 の「パネルの行を集めた列」は、この列の意味である。決定 16）。パネルごとの列は、パネルが部分として残るので作る
- **保管庫**（決定 13）: 索引の保管庫は、ピラミッドの保管庫と同じ範囲に 1 つ置く（1 つのプロットなら計画ごと、図なら図ごと。§4.8 の「層を作るタスク」と同じ範囲）。鍵は Issue #401 の決定 4（x の列、y の列、それぞれの変換の参照、範囲、行の範囲）で、同じ鍵の層とプロットは 1 つの索引を使い回す。寿命は参照の数で決め、0 になったら索引を `Dispose` する。保管庫は計画のスレッドだけが触る。仕様が変わったときは、新しい計画が索引を取った後に、古い計画が放す。そのため、仕様を変えても索引を作り直さない（1e9 点の構築は 45〜145 秒、上の「索引の持ち主」）。エンコードの写しは、索引の項目の下に（スナップショット、色の列、大きさの列、スケール）の鍵で持つ
- **分けた層の粗い密度**（決定 23）: 行 R3d3 までは、色のカテゴリで分けた層の部分の索引を 1 つずつ作るので、後の部分の粗い密度が前の部分の完全な構築を待つ（上の「索引の持ち主」。1e8 点の塊で 7.6〜8.0 秒、PR #529）。行 R3d3 からは色と形のカテゴリで部分に分けず 1 つの索引になるので、粗い密度は、1 つの層と同じく、その索引の粗いスナップショットで描く。ファセットのパネルで分けた層は、パネルの索引を 1 つずつ作ることは変わらない（256 パネルの構築の時間は、上の「部分」のとおり試作で測る）。分けた層の粗い密度が出るまでの時間を、§9 で要件 P-15 と比べ、§10 で試験する
- カテゴリごとの密度の持ち方は、行 R3d1 の「持ち方」のとおり試作で決める

**試作で決めること（行 R3d1〜R3d3、Issue #517）**

次の値は、試作（Issue #517、条件は §9 の「散布の色のカテゴリと点ごとの色」）の結果で決め、この節とロードマップの行の文に書く。

- カテゴリごとの密度の持ち方（疎なタイル、K チャネル、部分ごとの索引）と、多い部分を P-3 に入れる合成の形。行 R3d1 の部分ごとの索引の上では、K = 8 は P-3 に入り、K = 64 は境、K = 256 は入らなかった（§9 の「散布の色のカテゴリと点ごとの色」の結果）。多い部分を P-3 に入れる形と、1e9 点の 8 カテゴリの計測は、持ち方と一緒に行 R3d3 で決める（Issue #499 の決定 24・26）
- 行 R3d2 の分（和のタイルのメモリ、並べ直す時期、`SizeBy` の P-4、ビットの割り当て）は、結果が出て、上の「行 R3d2 のエンコードの列」に書いた（Issue #499 の決定 29〜35）
- 256 パネルの構築の時間と要件 P-15。行 R3d3

**索引の道の polar（行 R3e2、Issue #504 の決定 5）**

- **道と上限**: polar のパネルの point の層は、行の数が 131,072 以下なら CPU の道（行 R3a）で、131,072 を超え 1e7 以下なら索引の道で描く。1e7 を超えたら、層の番号と行の数と上限と要件 G-7（polar は 1e7 点まで）を書いた `InvalidOperationException` にする（コンパイルの検査、§4.8。上の「上限と例外」と同じ型）
- **密度は持たない**: `Auto` も `Density` も生の点で描き、`Density` を検査で断らない（上の「道」の CPU の道の層と同じ前例）。密度タイルは画像の命令（`DrawImage`）の軸に沿った矩形で描くので、極座標に曲げられない。曲げるには新しいパイプラインが要り、行 R3b1 の決定 25（新しい命令・シェーダ・パイプラインを作らない）に反する。層は 1e7 行以下なので、生の点で描く画面内の点も 1e7 以下である。密度に替わらない代わりに、予算と予測時間で点を間引く（下の「予算と時間の段」）
- **写し方**: 常駐の点とセルの表は cartesian と同じ形で、セルの表の基準の画素と倍率は伸ばした空間（角度の画素 a、半径の画素 c、§4.4 の行 G11）の画素で持つ。頂点シェーダは a と c を求めてから、θ = σ · (`Start` + a / L · 2π) と r = r0 + c で描画先へ写す（§4.4 の行 G11 の式）。写す範囲の外（c < 0 と、c > R − r0 + 0.25（`OuterTolerance`））の点は、CPU の道（`PolarTransform.Map` が NaN にする）と同じく描かない（c < 0 は、下の「範囲の端」の内側の縁の幅の外）。ただし、外側の切れ目から c の `float32` の丸めの幅の中にある点は、CPU の道と描くかが食い違うことがある（下の「角度の写し方」の「範囲の端」）。角度は一周に回す（`PolarTransform.Map` と同じ）
- **角度の写し方**（Issue #806 の決定 1。値は GPU の試作、Issue #514 の Result による）: 角度は、CPU が倍精度で求めた表を引き、小数の角度の分だけ小さく回して写す（試作の Rotate）。頂点シェーダの `sincos` は使わない。行 G11 の極座標の台形も、GPU の sin と cos で辺の向きを求めると WARP で 0.006 画素ずれたので、CPU の倍精度の向きを持たせている（§5.3）
  - **表**: CPU が、L 個の角度 $\theta_k = \sigma \cdot (\mathrm{Start} + 2\pi k / L)$（$k = 0, \dots, L - 1$）の $(\sin\theta_k, \cos\theta_k)$ を倍精度で求め、`float32` にして GPU に置く。表は円の (L, `Start`, σ) の組で決まる
    - **持ち主**（Issue #806 の決定 4）: 表は、バックエンドの常駐の点のパイプラインが、(L, `Start`, σ) の組ごとに 1 つ持つ。記録は表を持たず、常駐の点の記録に 3 つの値を載せる
    - **計画ごとにしない理由**: ファセットのパネルの R は、パネルごとの角度のラベルの帯（free の theta）で違いうる（`PlotGuides` はパネルごとに `PolarTransform` を作る）。Core の計画に GPU の資源を持たせないのは、色の表と同じく、`RenderList` が値だけを運び、資源はバックエンドが持つためである
    - **使い回し**: パイプラインは、持っていない組の表を、その記録を描くときに倍精度で求めて GPU に置き、同じ組のパネルは 1 つの表を使う。表の並びは、1 つのフレームで使う表の数まで伸ばす。新しい組には、そのフレームで使っていない、最も前に使った表を作り直して使う（上の「描き方」の色の表のテクスチャの行と同じ形）。デバイスの喪失の後は、描くときに作り直す
    - **大きさ**: 1 つの表は L × 8 B で、R = 4,000 なら L = ⌈2π · 4,000⌉ = 25,133 なので 201,064 B である。R は描画先の辺（16,384 以下）の半分以下なので、L ≤ ⌈2π · 8,192⌉ = 51,472 で、1 つの表は 411,776 B 以下である。並びの全部は、1 つのフレームに描く polar のパネルの、違う組の L の和 × 8 B 以下である
    - **作るとき**: 同じビューを描くフレームは表を作らず、確保しない（不変条件 3）。表を作るのは、R・`Start`・`Clockwise` が変わったフレーム（配置が変わるか仕様が変わったフレーム）と、デバイスの喪失の後だけである
  - **引き方**: 頂点シェーダは、角度の画素 a の ⌊a⌋ を [0, L) に回した番号 k で表を引き、小数の角度 $\delta = \sigma \cdot (a - \lfloor a \rfloor) \cdot 2\pi / L$ だけ回す。δ の sin と cos は 3 次の近似 $\sin\delta \approx \delta - \delta^3 / 6$ と $\cos\delta \approx 1 - \delta^2 / 2$ で求め、向きを $(\sin\theta_k \cos\delta + \cos\theta_k \sin\delta,\ \cos\theta_k \cos\delta - \sin\theta_k \sin\delta)$ とする。$|\delta|$ は $2\pi / L$ より小さい
  - **基準の画素**: セルの表の角度の軸の基準の画素 p は、CPU が倍精度で [0, L) に回してから（$p - \lfloor p / L \rfloor \cdot L$）、`float32` にする。角度の画素は L ごとに同じ所なので、描く位置は変わらない。回さずに `float32` にすると、ずれが |a| とともに増える。試作では、約 100 周先の点のずれが、Table で 0.031 / 0.22 px、Sincos で 0.070 / 0.59 px だった（R = 540 / 4,000）。回すと、表を引く案のずれは範囲の中と同じ値（2.2e-3 px 以下）に戻った。試作のセルは一周より小さい格子だったので、セルの中で点が基準から何周も離れる場合は、次の「セルの中の周」で抑える
    - **セルの中の周**（Issue #806 の決定 9、オーナー、2026-12-19）: 角度の軸ではセルを間引かないので（下の「セルを間引かない」）、索引の 1 つのセルが何周にもわたり、点が基準から何周も離れうる（深く拡大した葉も、角度の軸では何周にもわたる）。基準の画素を回しても、点の目盛りの基準からの差 d を `float32` にして倍率を掛けると、丸めが d とともに増える。そこで、CPU は角度の軸のセルごとに、一周の目盛りの数 U = L ÷ |倍率| を、整数の部分（`uint`）と小数の部分（`float32`）の 8 B で、セルの表とは別の並びに置く。倍率は、セルの表の `float32` の倍率でなく、倍精度の値（軸の 1 目盛りの画素 × セルの広がり ÷ 2^32）を使う。`float32` の倍率から求めた U は、倍率の丸め（2^-24 まで）の分だけ一周からずれ、そのずれが引く周の数だけ積もる（試作の実装では、1e5 周の点が R = 4,000 で 47.5 px ずれた）。U が 2^32 以上のセル（一周に満たないセル）と、値を定義域に留める角度の軸のセルは 0 で、周を引かない。cartesian のセルの表とそのシェーダは変えない
      - 頂点シェーダは、d が U の整数の部分以上なら、m = ⌊d ÷ U⌋ を整数で求め、(d − m · U の整数の部分) を `float32` にしてから、m · U の小数の部分を引く。周は描く位置を変えない。周を引いた差は一周（L 画素）までなので、その丸めは範囲の中の点と同じ程度である
      - 角度の画素 a = 基準の画素 + 差の画素 は、基準の画素が [0, L) で、差の画素も一周までなので、2L 近くまで届く。`float32` の和は、L から 2L の間では [0, L) の中の半分の精度になる。そこで、基準の画素と差の画素を、それぞれ整数の画素と小数に分けて足し、整数の画素で表を引き、小数で回す（上の「引き方」）。値を定義域に留める角度の軸では、留めた a を分ける
      - ずれ（131,073 点の一様な点、角度は 1〜1e5 周にわたり、索引の最も広いセルはその半分の周にわたる。`PolarScene` の `drift`、R = 540 / 4,000 の最大）: 周を引かない形（コミット `ff313ec`）では、ハードウェアで、1 周 2.8e-4 / 1.9e-3 px、10 周 1.9e-3 / 1.3e-2 px、100 周 1.3e-2 / 0.12 px、1,000 周 0.11 / 0.85 px、1e4 周 1.7 / 7.3 px、1e5 周 19 / 138 px で、周とともに増えた。周を引いて分けて足す形（コミット `378b559`）では、どの周でも 2.1e-4〜5.1e-4 / 1.7e-3〜3.5e-3 px で、周によらない。WARP も同じ程度だった（引かない形で 1e5 周 22 / 121 px、引く形で 2.3e-4〜5.1e-4 / 1.7e-3〜3.6e-3 px）。引く形のずれの最大は、試作の範囲の中の値（3.0e-4 / 2.3e-3 px）の約 1.6 倍である。周を引いた差が、試作の小さいセルの差より長く（一周まで）、その `float32` の丸めと倍率の `float32` の丸めが、それぞれ 2^-24 × L まで加わるためである。1 周（最も広いセルが半周）では、分けて足すことで、試作の値より小さくなった（1.7e-3 px）。1e7 点の `Points` の層の GPU 時間の p50 は、周を引かない形との差が、1 周と 1,000 周、直径 2 と 6、一様と中央の塊の 8 場面で、2 巡の測定で、差は −1.7〜+1.3 % で回の揺れの中だった（`docs/benchmarks/r3e2-polar-points.md`。1 フレームの予算より小さい差なので、交互の 20 回の測定で詰めない）
    - **値を定義域に留める角度の軸**（Issue #806 の決定 4）: 角度の軸が `Clamp` のときは、基準の画素を回さない。頂点シェーダは、cartesian と同じく、a を定義域の両端の画素（0 と L）の間に留めてから表を引く（§5.5.2 の「常駐のセルとページ」の留め方）。回した基準の画素から求めた a は、真の画素から L の倍数だけずれた値なので、それを留めると、定義域の外の点が端に留まらず、一周回った所に描かれる。留める軸では、描く a はどれも [0, L] にあるので、回さなくても精度は範囲の中と同じである。定義域の中の点を持つセルの基準の画素は、ビューの下端をセルの中に留めた所かセルの角で、どちらも [0, L] にある。定義域の外の点だけを持つセルは、基準の画素が遠くても、点は端の画素に留まる。これで、CPU の道（`CartesianTransform.Map` が値を定義域に留めてから写し、`PolarTransform.Map` が一周に回す）と同じ所に描く。留めない角度の軸では、上のとおり回す。留める軸でも回して、留めを CPU に移す形は採らない。留めは点ごとの仕事で、CPU がセルの単位ではできないためである
  - **セルを間引かない**: 角度の軸では、画面にかかるかどうかでセルを間引かない。角度の画素が [0, L) の外にあるセルも、一周に回って円の上に描かれるためである。画面にかかるセルの判定は、半径の軸だけに使う
  - **ずれ**（試作の計測。頂点シェーダの出力をストリーム出力で読み、`PolarTransform.Map` の倍精度の式と比べた。参照機 RTX 3060 Ti と WARP、1,920 × 1,080、NativeAOT の Release）: 範囲の中の最大のずれ（ハードウェア / WARP）は、R = 540 で Rotate 2.9e-4 / 3.0e-4 px、Table 4.1e-4 / 4.4e-4 px、Sincos 8.6e-4 / 1.8e-3 px だった。R = 4,000 では Rotate と Table が 2.2e-3 / 2.3e-3 px、Sincos が 7.2e-3 / 1.35e-2 px だった。伸ばした空間の a と c を `float32` で求める段のずれ自体が 2.5e-4 px（R = 540）と 1.95e-3 px（R = 4,000）で、Rotate のずれはこれとほぼ同じである。WARP の `sincos` は、ハードウェアの 2.4〜7 倍ずれ、行 G11 の 0.006 px を超える
  - **画像**: WARP は、どの案でも決定論的だった（2 つのプロセスと繰り返しで、中心はビット単位、画像はバイト単位で同じ）。ハードウェアと WARP は、CPU の道も含めてどの道でも画素が一致しない。1e5 点、6 px、不透明度 0.6 で、違う画素は CPU の道 97,057 px、Rotate 97,217 px、Sincos 102,617 px で、差は最大 3 段階だった。そのため、ゴールデン画像は WARP だけで比べる。WARP で CPU の道の画像と違う画素は、Rotate 7,795 px、Table 20,706 px、Sincos 28,153 px だった（cartesian の常駐の点とその CPU の道では 8,924 px）
  - **範囲の端**: 内側の縁 c = 0 では、CPU の道と描くかが食い違う点はなかった（試作の格子）。製品の索引では、点の目盛りはセルの広がりの 2^-32 への切り捨てなので、c = 0 の値は、セルの 1 目盛りまで 0 の下に読まれ、`c < 0` で切ると描かれない（行 R3e2 の WARP の検査で、c = 0 の 64 点が描かれなかった）。そこで、頂点シェーダは、0 の下の幅「セルの 1 目盛りの画素 + 2^-23 ×（c の基準の画素と差の画素の絶対値の和）」（c の `float32` の和の丸めを含む）の中の点も描く。幅は R = 4,000 でも 5e-4 px ほどで、これで c = 0 の点は CPU の道と同じく描かれる。真の c が 0 の下でこの幅の中にある点は、CPU の道（`PolarTransform.Map` が NaN にする）は描かず、頂点シェーダは描くので、食い違う。この食い違いは限界として残す（Issue #806 の決定 12）。外側の切れ目 R − r0 + 0.25 の ±0.001 px に置いた 10 万点では、821〜5,667 点が食い違った。どれも、切れ目から c の `float32` の丸めの幅（R = 540 で 3.1e-5 px、R = 4,000 で 1.14e-4 px）の中の点である。この幅の中の食い違いは限界として残す
  - **GPU 時間**（試作の計測。1e7 点、R = 540。GPU はすべての区間で P0（1,890〜1,950 MHz）で、ほかのプロセスが 2.4〜15.8 コアを使っていた）: 案の間の差は、直径 2 で 0.01 ms 以内だった。p50 は cartesian の常駐の点に対して、直径 2 で +5.8〜8 %、直径 6・一様で +39〜46 %（10.35 → 14.4〜15.1 ms）、直径 6・中央の塊で +18〜22 %（16.2〜16.8 → 19.35〜20.03 ms）長い。描画先の位置を CPU が倍精度で求め、cartesian の点として同じ順で描いた対照が、polar の案と 0.1 ms 以内で並んだ。したがって、増えた分は頂点シェーダではなく、点の落ちる場所による（一様な角度と半径の点は、画面では中心に寄る）
  - **採らなかった形**: Sincos（`float32` の `sincos`）、Turns（周の単位で [−1/2, 1/2) に寄せてから `sincos`）、Table（表を ⌊a⌋ と ⌊a⌋ + 1 で引いて線形に補間する）。理由は `docs/design-decisions.md` の「索引の道の polar の点の角度: …」の項にある
- **予算と時間の段**（Issue #806 の決定 2・3、オーナー、2026-12-19）: 試作の直径 6 DIP・中央の塊の 1e7 点の polar の層は、GPU の p95 だけで 19.5〜20.5 ms で、要件 P-4 を満たさない（上の「角度の写し方」の「GPU 時間」）。行 R3b2 の間引きはバイトの予算だけで決まり、この層は間引かれない。1e7 点の要るバイトは 1e7 × 12 B = 120,000,000 B（114.4 MiB）で、予算 268,435,456 B の中に収まる。ほかに層がなければ f = 268,435,456 ÷ 120,000,000 = 2.24 で、段は 1 のままである。そこで、polar の層を予算の `Points` の層として数えたうえで、`Auto` と `Density` の層に時間の段を足す
  - **予算の役**: polar の層は、`Draw` が `Auto`・`Density`・`Points` のどれでも、予算の `Counted` の役（`Points` の層の役）に入り、f の段で間引かれる（上の「`Points` と予算」）。`DensitySwitch.Read` は polar の層に `Draw` によらず `Counted` を返し、`Auto` の層に `Summed`、`Density` の層に `None` の役を与えない。そのため、polar の層は、パネルの点の数の和（上の「重なる層の和」）にも、tick の時間の和（上の「tick の時間の和」）にも、密度に替える層（上の「替える順」）にも入らず、密度に替わらない（上の「予算」と「和に入る層」の文のとおり）。暫定の印と `PointFraction` は、間引いた `Points` の層と同じに扱う。`PointFraction` が返す最小の段には、polar の層の描いた段も入る
  - **時間の段**: `Auto` と `Density` の polar の層は、f の段に加えて、時間の段を持つ。段は f と同じ等比の段（1、1/2、…、1/512）である。段 s の予測時間は、上の「予測時間」の式に、間引いた点の数と最大のビンを入れた $\hat{T}_s = 1.56 + 6.11\, s n + 0.0690\, s n A (s \rho)^{0.37}$ ms とする。n は描くセル（角度の軸では間引かず、半径の軸で、写す範囲を印の届く幅だけ広げた範囲にかかるセル。記録が描くセルと同じ）の点の数の和を 1e7 で割った値（Issue #806 の決定 7）、A は印の直径の円の面積（物理画素）、ρ は下の「ρ」である。ブロックの中はかき混ぜてあるので、先頭の割合 s を描くと、どのセルの点もおよそ s 倍になる。予測時間は、`Auto` の層の $\hat{T}$ と同じく、利用者の `GpuTimeScale` と追う比の積を掛けてから、境目 14.1 ms と比べる
    - 下げる: 今の段の予測時間が 14.1 ms 以上なら、そのフレームで、予測時間が 14.1 ms を下回る最も大きい段にする。1/512 でも下回らなければ、1/512 にする（時間の段だけでは、点を描かない段にしない）
    - 上げる: 上の段の予測時間が 14.1 ms の 0.8 倍（11.28 ms）を下回り、最大のビンを 4 倍にした予測時間も 14.1 ms を下回るときに上げる。上げる先は、2 つの条件を満たす最も大きい段である（`Auto` の層の戻りと同じ帯と条件。上の「入れ替わりを抑える」と「水準が替わるところ」）
    - 覚えた段のない層（最初のフレームと、`Draw` が替わったフレーム）は、予測時間が 14.1 ms を下回る最も大きい段から始める。段は層ごとに覚える
    - 描く段: 時間の段と f の段の小さいほう（点の少ないほう）である。f の段は今の帯で決める（上の「段の帯と、f が飛ぶ所」）
  - **ρ**: 半径の軸で写す範囲 [0, R − r0] にかかるセル（角度の軸では間引かない。上の「セルを間引かない」。印の届く幅では広げない。cartesian の見積もりがビューにかかるセルで取るのと同じ。Issue #806 の決定 7）ごとに、伸ばした空間のセルの点の数を、扇の面積で割り、その最大を ρ とする。扇の面積は、角度の画素の幅 Δa と、半径の画素の範囲 [c0, c1] から、$\min(\Delta a, L) \cdot \frac{\pi}{L} \cdot \left((r_0 + c_1)^2 - (r_0 + c_0)^2\right)$ 物理画素とする。範囲に全部入るセルは、セルの半径の画素の範囲の扇で割る。範囲が切るセル（c0 < 0 か c1 > R − r0）は、セルと同じ半径の幅 W = c1 − c0 の帯を範囲の中に置き、その扇で割る。帯は切れた所から始め、[0, R − r0] に収まるように内へずらす。内側の縁で切れたセルは [0, W]、外側の縁で切れたセルは [R − r0 − W, R − r0] の帯になる（Issue #806 の決定 14、オーナー、2026-12-20）。W が R − r0 より大きいセルは帯が範囲に収まらないので、点の全部を、内側の縁から置いた幅 W の帯 [0, W] の扇で割る。この帯は範囲に切らない（Issue #806 の決定 15、オーナー、2026-12-20）。例: 範囲が 100 画素、r0 = 0、W = 150、30,000 点、一周のセルは 30,000 ÷ (π × 150²) ≈ 0.424 になる。範囲の中の割合の点の数（30,000 × 100 ÷ 150）を範囲の扇で割る形（0.637）と、点の全部を範囲の扇で割る形（0.955）は採らない。範囲が切るどのセルも、セルと同じ幅の帯の扇で割る 1 つの決まりにするためである。半径の幅のないセルは、範囲にかかれば点の全部を 1 物理画素で割る。1 物理画素より小さい扇は 1 物理画素で割る（cartesian の見積もりがビンの面積で割るのと同じく、小さいセルで値が限りなく大きくならないようにする）。帯をセルの幅のまま範囲の中に置くのは、範囲の端にわずかにかかるセルを切った小さい扇の面積で割ると、ρ がそのセルの密さの何十倍にも跳ぶためである。行 R3e2 の計測で、拡大の台本の 1 フレームで ρ が 401 から 32,621 に跳び、段が 1〜2 フレームだけ下がって戻ることを繰り返した。点の数を切った幅の割合だけにしても（決定 13）、内側の縁（r0 = 0 なら中心）では、切った幅 w に点の数が比例し、扇の面積は w² に比例するので、ρ が 1/w で大きくなる。直径 6 DIP の台本で ρ が 274.9 から 2,461.7 に跳び、段が 600 フレームで 16 回替わった（`docs/benchmarks/r3e2-polar-points.md` の「段の動き」）。cartesian の見積もりも、セルの点の数をセル全体の面積で割る。cartesian の伸ばした空間の画素の面積で割らないのは、同じセルでも中心に近いほど画面の面積が小さく、点が画面で中心に寄るためである（上の「角度の写し方」の「GPU 時間」）
  - **`Points` の polar の層**: cartesian の `Points` の層と同じく、f の段（バイトの予算）だけで間引き、時間の段を持たない
  - **限界**: 予測時間の式の係数は cartesian の点で合わせたもので、試作では、直径 6・中央の塊の polar の層の p50 が cartesian より 18〜22 % 長かった。式が polar に合うかと要件 P-4 は、行 R3e2 の実装の計測で確かめる（§9 の「索引の道の polar の点」）。polar の層の予測時間は、tick の時間の和に入れない（`Points` の層と同じ）。そのため、polar の層と cartesian の `Auto` の層を同じ tick に描くと、それぞれが境目の下でも、和が 16.7 ms を超えることがある
  - **追う比**（Issue #806 の決定 5、オーナー、2026-12-19）: polar の層の描く段 s での予測時間の項（$\hat{T}_s$ の固定の項の外）は、追う比を取るフレームの見積もりに入り、polar の層だけを描くフレームからも比を取る（上の「比を取るフレーム」）。cartesian の `Points` の層も同じく見積もりに入る。入れないと、`Points` か polar の層を同じフレームに描いたときにその GPU 時間の分だけ比が大きく出て、polar だけのプロットでは比を取れず、低いクロックを追えない。式のずれ（試作では、直径 6・中央の塊の polar の層が cartesian より 18〜22 % 長い）は比に入る。比が大きく出ると、時間の段はより小さい段になり、`Auto` の層は早く密度に替わるので、ずれは P-4 の安全な側に向く。当てはまりは、§9 の「索引の道の polar の点」の計測で確かめる
- **ヒットテストと選択**: polar のパネルは今と同じく答えない（§6.3、Issue #341 の決定 1）

#### 5.5.3 その他の Geom

- **行 G4**（Issue #120）: 数の列の Geom を、CPU が倍精度で画素まで写して記録する（§4.4 の cartesian の変換）。1 フレームに記録する量は、どれもパネルの画素の数か定数で抑える（要件 R-1、不変条件 2）。W と H はパネルの幅と高さ（行 G10 の flip では、x のデータが縦、y のデータが横になるので、下の W と H、画素列と画素行を入れ替えて読む。x に沿う Geom は 4H と画素行、横の rule は 4W と画素列になる、§4.4）。行 G11 の polar では、W と H を伸ばした空間の沿う向きと横切る向きの画素の数と読み、記録の段で極座標へ写す（折れ線は弦とのずれ 0.25 画素以下の小片、矩形と台形は `DrawSectors`、§4.4）。どの Geom でも、写した値が有限でない点・端を持つ要素は描かない（log の x で 0 以下になる bar の端、NaN の値。線は §4.2 のとおり切れる）。例外は area と bar の `Baseline` で、パネルの端に寄せる
  - **step**: X は単調非減少。線と同じく M4 で点を引き（§5.5.1）、点の間を `Mode` の階段にして 1 本の折れ線で記録する。After は (xᵢ, yᵢ) → (xᵢ₊₁, yᵢ) → (xᵢ₊₁, yᵢ₊₁)、Before は (xᵢ, yᵢ) → (xᵢ, yᵢ₊₁) → (xᵢ₊₁, yᵢ₊₁)、Middle は 2 点の x の中点で縦に進む。M4 は画素列ごとの first・min・max・last を保つので、間引いた階段は間引かない階段と同じ画素列に同じ縦の幅を描く
  - **area**: X は単調非減少。M4 で点を引き、画素列ごとに台形を 1 つ作って `DrawColumns`（§5.1）で塗る。列の中に点がなければ、一方の縁は列の左右の辺での補間（隣り合う点を結ぶ直線）で斜めになり、もう一方は `Baseline` である。線が `Baseline` をまたぐ列は、縁が交わり、蝶ネクタイの形に塗られる（§5.1 のカバレッジは順によらない）。列の中に点があれば平らにし、上は max(左右の辺での値, 列の点の max, `Baseline`)、下は min(左右の辺での値, 列の点の min, `Baseline`) とする。平らにした列は、点が列の中の極小か極大のとき、線より最大で「隣り合う線分の傾き × 列の幅（1 画素）」だけ広く塗る（大きなデータでは画素列の中の点の min と max そのもので、誤差はない。少ないデータで、点のある列だけに出る）。`Baseline` の画素は、有限に写らないか domain の外なら、パネルの端（y の下端、reverse なら上端）に寄せる。log の y で既定の 0 は −∞ に写るので、軸の下端まで塗る（clamp と同じ扱い、PR #121 のレビュー）。`Outline` があれば、y の線を線と同じ道で記録する
  - **band**: X は単調非減少。YMin と YMax のそれぞれのピラミッドで、同じ境界の M4 を引き、画素列ごとの台形の上を YMax、下を YMin で area と同じ規則にする（YMax は max、YMin は min を取る）。`Outline` があれば YMin と YMax の 2 本の線を記録する
  - **bar**: X は単調非減少。見える棒（x が、x の domain を棒の幅の半分ずつ外へ広げた範囲に入る要素。端で半分だけ見える棒も描く。`UniformColumn` は算術で、保存された X は境界の二分探索で数える。M4 と同じ）が 4W 以下なら、棒ごとに [x − 幅/2, x + 幅/2] × [`Baseline`, y] を `DrawRect` で記録する。`Baseline` の画素は area と同じくパネルの端に寄せる。4W を超えたら、M4 の画素列ごとの max（`Baseline` より上）と min（下）で、画素列の幅の棒を 1 つか 2 つ記録する。幅の既定は、`UniformColumn` なら刻み × 0.9、保存された列なら (x の最大 − 最小) / (要素の数 − 1) × 0.9（最大と最小が等しいときは、要素が 1 つのときと同じ 0.9。PR #125 のレビュー）（チャンクの統計だけで求まる平均の間隔。隣り合う差の最小は全要素の走査が要るので使わない。間隔が不揃いで棒が重なるときは `Width` を与える）。要素が 1 つなら 1 × 0.9
  - **カテゴリの x の bar**（行 G7b、Issue #159）: 1 つのカテゴリに行が何本あっても、カテゴリごとに、根元から行の y の最大まで（最大が `Baseline` より上のとき）と、最小まで（最小が下のとき）の棒を、band の幅で描く。数の x の bar が 4W を超えたときの、画素列ごとの棒と同じ形である。カテゴリごとの最小と最大（NaN と欠けの行を除く）は、ワーカーがカテゴリの番号と Y のチャンクを 1 度なめて作り（O(N)、§8.1）、Y の列の版と一緒に持つ。行 I2c から、同じなめで、最小と最大の行も持つ（ヒットテストが描いた端の行を返すため、§6.3、Issue #355 の決定 3。同じ値の行が複数あれば、最初の行）。ワーカーのなめ方は下の「なめ方」である。ワーカーは続けて、その最小の並びと最大の並び（番号の順、長さ n）の上に `MinMaxPyramid` を作る（n ≤ 1e5 なら小さい）。フレームは、待ちの段（行 G4 の統計と同じ）の後、band が 1 画素以上ならカテゴリの数だけ働く。行を 1 本ずつ重ねて描かないのは、フレームの仕事が行の数で増え、要件 R-1 に反するからである（`design-decisions.md`）
    - **なめ方**（Issue #798 の決定 1・7）: ワーカーは、チャンクごとにカテゴリの数の長さの配列を作らない。仕事は決まった数の部分を持ち、1 つの部分は 1 つの仕事である。部分の数は、部分の和が 268,435,456 B（256 MiB） を超えない数を、1 以上、プールのワーカーの数以下に収めた値で、カテゴリの数とワーカーの数で決まり、チャンクの数より多くしない（Issue #798 の決定 4）。和を足す仕事（行 G5b の count など）の上限 8 は、足す順を機械によらず決めるためのものである。最小と最大は、どの部分がどのチャンクをなめたかで結果が変わらないので、この上限を持たない。部分の仕事は、層の行の区間にかかるチャンクを、共有の番号（`Interlocked` で 1 つずつ進める）から 1 つずつ取り、残りがある間なめて自分の部分に書く（決定 7）。ほかのプロセスに止められたワーカーのチャンクは、ほかの部分の仕事が取る。チャンクが残っていなかった仕事は部分を作らない。部分は、カテゴリごとの最小・最大とその 2 つの行の 32 B を 1 組にした並びである。並びの始まりを 64 B に揃え、1 組を 1 つのキャッシュラインに収める（1 行が読み書きするのは 1 つのキャッシュライン）。全部の部分の仕事が終わったら、最後に終わったワーカーが、作られた部分を合わせて最小と最大の並びとその行の並びを作り、部分を捨てる。部分は仕事の間だけのメモリで、和で 268,435,456 B（256 MiB） まで、部分が 1 つならカテゴリの数 × 32 B である。1 つの仕事はチャンクを番号の順に取るので、部分の中の行は上がっていく。同じ値の最小と最大は、部分の中でも合わせるときも行の小さい方を残すので、結果は部分の数にも、どの部分がどのチャンクを取ったかにも、終わる順にもよらない。仕事は O(N + 部分の数 × カテゴリの数) で、合わせるのは部分の数の回だけである。カテゴリが多く部分が 1 つになると（4,194,305 カテゴリ以上。2^22 で部分は 2 つ）、1 本のワーカーが層の行を全部なめる。チャンクごとに配列を作って 1 つのロックの下で合わせる形は、O(チャンクの数 × カテゴリの数) になる。この形のカテゴリの x の line のセルの仕事は、1e9 行・1e6 カテゴリで 45.9 秒かかった。チャンクを部分の数の続いた区間に前もって分ける形は、上限 8 でも上限をワーカーの数にしても、1e4 カテゴリでチャンクごとの配列の形より遅かった（`design-decisions.md`、`docs/benchmarks/r3e1-categorical-x.md`）
  - **画素より多いカテゴリ**: band の幅が 1 画素未満なら、カテゴリを、band の始まりが入る画素列ごとにまとめ、その最小と最大の棒を 1 画素列に 1 本か 2 本描く。番号は band の始まりへ単調に写るので、画素列ごとのカテゴリは番号の連続した区間になる。その区間の最小と最大は、上のピラミッドの水準から引く（数の x の bar の 4W を超えた道と同じ、§5.5.1・`ColumnEnvelope`）。フレームの読み出しは画素列の数で抑えられ、n によらない。ピラミッドを作らずに n 個を読むと、フレームの仕事はカテゴリの数（1e5 なら 1e5 回の読み出し）で、画素で抑えられない（PR #160 のレビュー）
  - **カテゴリで分けた系列**（行 G7c、Issue #168）: `ColorBy` か `FillBy` にカテゴリの列を持つ層は、カテゴリごとの系列を、層の Geom のふだんの道で描く。系列の行の選び方は 2 つで、カテゴリごとに自動で選ぶ
    - **区間を調べる**: ワーカーがカテゴリの列の番号を 1 度なめ（O(N)）、カテゴリごとに最初の行・最後の行・行の数を数える。カテゴリの列は不変（行 G7b）なので、列ごとに 1 回だけで、カテゴリの列が持ち（`CategoricalColumn` の internal の欄、ほかの計画とも共有する）、カテゴリの数 × 24 バイトと、集める道が使うチャンクごとの数（チャンクの数 × カテゴリの数 × 8 バイト。1e9 行・256 カテゴリで約 2 MB）である（PR #173 のレビュー）。最後 − 最初 + 1 = 行の数なら、そのカテゴリの行は 1 つの区間に並び（カテゴリの順に並べた「長い形」のデータ）、区間の中に欠け（−1）もほかのカテゴリもない
    - **区間の道**: 区間に並ぶカテゴリは、行の区間の系列（§5.5.1）として、列の全体のピラミッドと X をそのまま使う。写さず、足すメモリはない。bar・errorbar・rule の境界の探索も区間の中で行う（行 G6b から、区間の中だけを二分探索する。rule の非減少の検査も区間だけで、列の版ごとに 1 回）
    - **図のプロット**（行 G6c）: 図の計画は、ピラミッドの表（列 → ピラミッド）を 1 つ持ち、全プロットの計画がそれを使う。同じ列を読む 2 つのプロットは 1 つのピラミッドを共有し、どのプロットも使わなくなった列のピラミッドを捨てる。全プロットの全パネルの M4 の組は 1 回の `ExtractTogether` で取り出す
    - **ファセットのパネル**（行 G6b）: パネルの分割は、この道を外側に 1 段重ねたもので、パネルの鍵（wrap は `By` のカテゴリ、grid の両方があれば行と列のカテゴリの組を 1 つにした鍵、§4.5）の区間か集めた列の上に、色のカテゴリで分けた系列（区間か集めた列）を作る。パネルごとに x の domain が違う（free）なら、パネルごとの境界と原点の M4 の組を作り、行 G6a の `ExtractTogether` で全パネルの組を 1 回で取り出す。Stat の群は（パネル、色のカテゴリ）の組で、区切りと範囲は §4.5 のとおり。区間のパネルでは、Stat・積み上げ・色の分割の計画も行の区間を受け取る（§4.5 の「区間のパネルの層」、Issue #243）。grid の鍵の区間の表は、行と列の 2 つの列の番号を 1 度なめて作り、集める道は鍵ごとに 1 回で、2 段に集めない（`Rows` で集めた上に `Columns` で集め直すと、集める道が 2 度になりメモリが増える）
    - **集める道**: 区間に並ばないカテゴリは、ワーカーが、そのカテゴリの行の X と Y（area は Y、band と errorbar は YMin と YMax）を行の順に集めたネイティブの列を作り、その Y にピラミッドを作る。行の順を保つので、X の単調性は元の列と同じである。X が `UniformColumn` なら、集めた X は値の列（整数の `UniformColumn` は `long`、ほかは `double`）になる。作るのは X・Y・カテゴリの列の版の組ごとに 1 回で（Y の `Invalidate` で作り直す）、2 度なめる（数えてから写す）。メモリは、集めるカテゴリの行の数 nc に対して nc × (X の値の大きさ + Y の値の大きさ) と、そのピラミッド（§3.3 の約 4.1 %）。すべての行が混ざる最悪では、1e9 行の `float` の Y と等間隔の `long` の X で 1e9 × 12 B = 12 GB と、Y のピラミッドの約 0.16 GB（`float` の 1e9 行で min・max が 143 MB と数が約 20 MB、§3.3）になる。データと同じ桁のメモリが要ることを、XML と §9 の計測の記録に書く
    - **学習**: 位置の domain は、系列ごとの Geom の範囲の和である。区間の道の系列は、その区間の範囲を読む（行 G6b で直した、Issue #243。行 G7c の実装は列の全体の統計（§3.2）を読み、区間ごとの統計を持たなかったので、ファセットの free の domain がパネルでなく列の全体になった）: `UniformColumn` は区間の最初と最後の行の値、値を持つ列（Y、並んだ X、bar の x、Stat の x、rect・segment・text・rule の列など、どれも同じ道）は、区間が覆うチャンクの統計（§3.2）と、区間の端の 2 つのチャンクの区間の行をなめた値から作る（O(チャンクの数 + チャンクの長さ)）。その結果を列の版ごとに層の計画が覚え、同じ版では読み直さない（実装で、ピラミッドに問い合わせる道とワーカーがなめる道を、この 1 つの道にまとめた。ピラミッドを持たない列にも使え、学習のたびに読まない）。欠けたカテゴリ（−1）の行はどの区間にも入らないので、domain に入らない。集める道の系列は、そのカテゴリの行だけを読む。行 G6b のこの変更は場面 (1)〜(35) の基準を変えない（色で分ける場面 (14) の区間は欠けの行を持たず、区間の和が列の全体と同じ）
    - **フレーム**: 系列ごとに Geom のふだんの道（M4 は系列ごとに 4W 点、bar の画素列ごとの道も系列ごと）。仕事は系列の数（256 以下）× 画素で抑えられる。記録は系列ごとに 1 本の折れ線か、1 回の塗りの呼び出し
    - **segment と rect**: ほかの Geom と同じく、区間に並ぶカテゴリは区間で、混ざるカテゴリは集めた列で描く（行 G7c の実装）。設計では記録の段で毎フレーム要素をなめて分ける形だったが、どの Geom も同じ 2 つの道に乗せると、分けた層の計画が Geom の種類によらず 1 つで済む。要素は 131,072 以下なので、集める列は 1 列あたり 1 MB 以下である
    - **カテゴリの x の bar**（行 G7b）を色のカテゴリで分けるときは、カテゴリごとの最小・最大（行 G7b のワーカーの仕事）を、色のカテゴリごとに作る（x のカテゴリの数 nx の並びを色のカテゴリの数 nk 本、1 度なめで）。メモリは nk × nx × 16 B とそのピラミッドで、行の数によらない（1e6 行でも nk = 256・nx = 1e5 なら約 410 MB で、ほとんどが空のセル）。そのため nk × nx ≤ 2^24（16,777,216。並び 2 本で 256 MB）を上限にし、超えたら nk・nx・上限を書いた `ArgumentException` にする（密度は作らず、例外の文でも予告しない。Issue #840 の決定 5）（PR #169 のレビュー、256 カテゴリの上限と同じ形でコンパイルが確かめる）。nk = 256 なら nx ≤ 65,536、nx = 1e5 なら nk ≤ 167 である。空のセルを持たない形（カテゴリの組ごとに詰める）は、画素列ごとにまとめる道がピラミッドの連続した区間に頼るので使わない。行 R3e1 から、色で分けたカテゴリの x の line と step にも同じ上限を掛ける（Issue #800 の決定 4、下の「カテゴリの x の line と step」）
  - **グループで分けた系列**（行 R3g、Issue #846）: `Group` を持つ line と step は、`GroupPlan` が系列に分ける。1 本ずつは、`ColorBy` の部分と同じ、行の区間の上の Geom の計画である。違うのは、数千本になるので、系列の数 × 決まった量になるものを共有することである
    - **区間を調べる**: ワーカーがチャンクごとに、同じ番号が続く行の並びを集める。どの系列の行も 1 つの並びなら、元の列をそのまま使い、写さない。並びの数は系列の数（とチャンクの数の和）を超えないので、超えたところで調べるのをやめる。行ごとに混ざるデータでは、最初の数千行で終わる。`ColorBy` の道の「チャンクの数 × カテゴリの数」の表（1e9 行を 5,000 グループと 256 色で分けると約 9.8 GB）は作らない
    - **1 回で集める**: 並びが 1 つでない系列が 1 つでもあれば、欠けのない行の全部を、系列の順（その中は行の順）に並べた X と Y の 1 組の列に集める。系列はその列の行の区間になり、ピラミッド・統計・表・仕様のノードは、系列の数によらず 1 つずつである。並び順は、グループ、次に色の、安定な計数ソート 2 回で決める（1 本のスレッドで、ワーカーはフレームに残す）。写すのはワーカーが集めた列のチャンクごとに行う
    - **3D の線**（行 K1c）: Z を持つ line は、Z も X と Y と一緒に集め、Z 軸の範囲も同じ行から学ぶ。平面の選択（§6.4）には入らない
    - **メモリ**: 集めるときは、行の数 × (X の大きさ + Y の大きさ + 元の行の番号 4 B) と、Y のピラミッド。どちらの道でも、系列ごとに、M4 の点の出力が min(4W + 2, 行の数) × 32 B かかる
    - **元の行**: 集めた行の番号は、上の並び順を引けば 1 回の読みで元の行になる。選択の行の集合も、これで戻す
    - **M4 の境界の探索**: 見える行が 4W 以下の区間は、画素列の境界ごとに探索せず、行を順に読んで境界と比べる。取り出す点は同じで、1 本あたりの仕事が W 回の探索から W 回の比較になる
    - **選択**: x の範囲は系列ごとに二分探索し、矩形と投げ縄は全部の行を 1 度だけなめる（系列ごとになめると、行の数ビットの並びを系列の数だけ作る）。強調の線（§6.4）は、全部の系列で 1 つのバッファに置く
    - **1 本の折れ線にまとめない**: 線は 1 本ごとに、重なりを 1 回と数えて塗る（§5.3 の 3 つの段）。何本もを 1 本にまとめると、系列どうしが交わる画素の色が、1 本ずつ重ねた色と変わる。そのため、描く段の 1 本あたりの費用（3 回の描画と定数の書き込み）は残る。計測は `docs/benchmarks/r3g-group.md`
    - **作る段と版**: `ColorBy` で分けた層と同じく、エンジンはフレームの外で作り、列の版が変わったら同じ列へ集め直す（§4.8）。`Group` の列を替えると作り直し、見た目だけの変化では作り直さない
  - **連続の色の要素**（行 G7c）: 数の色の列を持つ bar と rect は、要素ごとに色を写して `DrawRect` で記録する（§4.2）。数の x の bar は、見える棒が 4W を超えても画素列ごとにまとめず、131,072 まで要素ごとに描く。rect は今の上限のまま。カテゴリの x の bar は、カテゴリごとの最小・最大の代わりに、行ごとの棒を番号の順に重ねる（総数 131,072 以下）。1 フレームの記録は 131,072 × 32 B = 4 MB 以下で、rect の上限と同じ
  - **Position**（行 G5a、Issue #204）: 積み上げと並べ（§4.1 の「行 G5a の Position」）を、今の Geom の道に乗せる。1 フレームの仕事は、ほかの道と同じく画素の数とカテゴリの数で抑え、行の数で増えない。行の数で働くのはワーカーだけである
    - **カテゴリの x の積み上げ**: ワーカーが、x のカテゴリの番号・色のカテゴリの番号・Y のチャンクを 1 度なめ（O(N)、§8.1）、(色 k, x i) のセルごとに正の値の和と負の値の和を `double` で作る。和を足す順は、チャンクを決まった数（セルの数だけで決まる 8 以下。部分の和が 256 MB を超えない数）の組に分け、組ごとにチャンクの順に足してから、組の順に足し合わせる。ワーカーの数や終わる順で和が変わらない（どの機械でも同じ値）。格子は行 G7b の「色のカテゴリで分ける」最小・最大と同じで、上限 nk × nx ≤ 2^24 も同じである。続けて、色の番号の大きい方から累積し、正の側の P_k(i) = Σ_{t ≥ k} 正の和(t, i) と、負の側の N_k(i) = Σ_{t ≥ k} 負の和(t, i) を作る（P_{nk} = N_{nk} = 0）。色 k の段は、正の側が [P_{k+1}(i), P_k(i)]、負の側が [N_k(i), N_{k+1}(i)] である。並びは色ごとに長さ nx の 2 本で、メモリは nk × nx × 16 B（行 G7b の最小と最大の並びと同じ）。`Fill` は、累積を作るときに、x ごとに P_0(i) と |N_0(i)| で割る（0 なら割らない）。分けない層の `Stack` は nk = 1 で、カテゴリごとの行の和の棒になる
      - **フレーム**: band が 1 画素以上なら、色ごと・カテゴリごとに、2 つの段を `DrawRect` で記録する（高さ 0 の段は記録しない）。band が 1 画素以上なのは nx がパネルの幅以下のときなので、記録は 2 × nk × W 個以下である
      - **画素より多いカテゴリ**: 行 G7b と同じく、band の始まりが入る画素列ごとにカテゴリの区間をまとめ、色ごとに、段の上端の並びの区間の最大と、下端の並びの区間の最小の矩形を描く。並びごとに `MinMaxPyramid` を作り（行 G7b と同じ）、フレームの読み出しは画素列の数 × 色の数で抑える。隣り合う群は 1 つの並びを共有する（群 k の上端と群 k − 1 の下端）ので、並びごとに画素列あたり 1 回、最小と最大を一緒に引き、群の順に描く（行 G5a の実装。群ごとに 2 回引くと、1e5 カテゴリ・8 群で 1 フレームの CPU が p95 で約 10 ms だった）。区間の中で値が揺れると、まとめた画素列で隣の色の段と重なることがある。色の番号の順に描くので、後の色が上に乗る
    - **数の x の積み上げ**: ワーカーが、系列（色のカテゴリごとの行の区間か集めた列、上の「カテゴリで分けた系列」）の X を併合して 1 度なめ（系列の X はどれも単調非減少）、x の和集合の上の点の列 U で、系列ごとの値 v_k(u) から累積の列 P_k(u)・N_k(u) を作る。U の X は値の列（X が `long` か整数の `UniformColumn` なら `long`、ほかは `double`）、累積は `double` の列で、累積の列ごとにピラミッドを作る（§3.3）。メモリは |U| × (X の値の大きさ + nk × 16 B) とピラミッド（約 4.1 %）で、|U| は和集合の点の数（下の area の端と 0 との交点で足す点を含む）である。同じ時刻の 8 系列、1.25e8 点ずつ（|U| = 1.25e8、`long` の X）で 1.25e8 × (8 + 8 × 16) B = 17 GB と、データ（1e9 × 12 B = 12 GB）より大きい。XML と §9 の記録に書く（行 G7c の集める道と同じ扱い）
      - **bar**: v_k(u) は、系列 k の x = u の行の値の和で、正と負を別に足す。u に行がなければ 0。U は、X の値が正確に等しい点を 1 つにまとめる
      - **area**: v_k(u) は、系列 k を自分の x の範囲（最初の行から最後の行まで）の中で線形に補間した値で、範囲の外は 0 である。範囲の端の u には、0 の点と値の点を同じ x で 2 つ置き、端で 0 から値へ縦に上がる（ggplot2 の `stat_align` は範囲の外の点を落として、端の少し外（範囲の 0.001 倍か、隣り合う x の差の最小の 1/3 の小さい方）に 0 の点を足す、`R/stat-align.R` の `compute_group`。HyperPlot は同じ x に置き、ずらす幅を持たない）。系列の中に同じ x の行が何本もあれば、最初の行の値をその u の左からの値、最後の行の値を右からの値として、2 点を置く（`stat_align` も最初と最後を残す）。どれかの系列の補間した値が、隣り合う u の間で 0 をまたぐなら、またぐ x に点を足す（`stat_align` も 0 との交点を和集合に足す）。正と負の段の境が、補間した線の上で 0 を通るようにするためである。整数の x では、交点の x を整数に丸め、前後の点と重なれば足さない（x の列を整数のまま持つため。境が 0 を通る x は最大 0.5 ずれ、足さない区間では境は 0 を通らない）。範囲の外を 0 で埋めるのは Vega-Lite の `impute`（`method: 'value'`、`value: 0`、`src/compile/data/stack.ts`）と同じだが、Vega-Lite は範囲の中の欠けた x も 0 で埋めて補間しないので、時刻のずれた系列が櫛の形に積まれる
      - **フレーム**: 系列 k の段を、正の側は YMin = P_{k+1}・YMax = P_k、負の側は YMin = N_k・YMax = N_{k+1} として、area は上の「band」の道で、bar は棒の上端と下端を 2 つの列から取る浮いた棒で描く。浮いた棒は、見える棒が 4W 以下なら棒ごとに [下端, 上端] の矩形を、4W を超えたら画素列ごとに下端の列の M4 の min から上端の列の M4 の max までの矩形を記録する。隣り合う系列は同じ累積の列を読み、ピラミッドも共有する（同じ Y の列を指すチャネルと同じ、§4.8）。仕事は、系列の数 × 2 本の M4 × 画素で、行 G7c の分けた band と同じ桁である。積んだ area の `Outline` は、段の外側の縁の 2 本（正の側の P_k と負の側の N_k）を線で記録する。段の内側の縁は、下の系列の外側の縁と同じ線なので描かない（同じ線を 2 度描くと、半透明の縁が濃くなる）。系列 k の値が 0 の区間（範囲の外を含む）では、系列 k と k + 1 の外側の縁が同じ線になり、2 度描かれる。区間ごとに線を切り分けると、縁の折れ線が値の 0 の所で切れて記録が増えるので、この重なりは受け入れる
      - **`Fill`**: 累積を作るときに、u ごとに P_0(u) と |N_0(u)| で割る（0 なら割らない）
      - **作る時と仕事**（行 G5a の実装）: 累積の列は、層の計画を作るときに作る。x の範囲を区切り（群の最小と最大の x の間を等分。行 2^20 につき 1 つ、256 まで。整数の x は整数の境）、区切りごとにワーカーが、数える走査と書く走査の 2 回をする。書く走査は、前の区切りの数の和の位置から書く。区切りの始めは、その前の行が残す状態（群が始まったか、最後の行、前の x での値と 0 との交点）から始めるので、1 本の走査と同じ列になる。どちらの走査も点ごとに k 系列の値を求めるので、仕事は |U| × k（書く量と同じ）と行の読み出し N である。行は群ごとに 4,096 行ずつ、チャンクから `double` の窓に読む。窓は走査の間だけ借りるので、そのメモリは同時に走る区切りの数（ワーカーの数）× 群の数 × 64 KB である。列の版が変わると |U| が変わりうるので、層の計画ごと作り直す（§4.8 の「索引（行 G5a）」）。bar は一番下の群も含めてどの群も浮いた棒（下端の列か 0 から上端の列まで）で描き、行のない x の高さ 0 の棒は記録しない
    - **並べ（dodge）**: 置く場所を変えるだけで、ワーカーの仕事は足さない
      - **カテゴリの x の bar**: 色 k の棒を、band [b, b + w] の中の場所 [b + w · k / nk, b + w · (k + 1) / nk] の真ん中に、幅 w / nk · (1 − `Padding`) で、行 G7b の色で分けた格子の最小と最大まで描く。band が 1 画素以上なら、場所が 1 画素より狭くても場所ごとに記録する（覆う割合で塗られる、§5.1）。band が 1 画素未満なら、場所を区別できないので、行 G7b の画素列ごとの道で、色の番号の順に重ねて描く（identity と同じ）
      - **数の x の bar**: 系列ごとに、棒の真ん中を §4.1 の式でずらし、幅を Width / nk · (1 − `Padding`) にして、ふだんの bar の道で描く。見える棒が 4W を超えて画素列ごとにまとめる道では、場所が画素より狭いので、ずらさずに重ねて描く
      - **errorbar と縦の rule**: 場所の真ん中に引く。band が 1 画素未満なら、bar と同じく重ねて描く
    - **カテゴリの x の errorbar**: ワーカーが、x のカテゴリ（色で分けるならセル）ごとに、YMin の最小と YMax の最大を 1 度なめで作る（行 G7b の最小・最大と同じ仕事で、2 つの列を読む。並びはそのピラミッドと一緒に持つ）。band が 1 画素以上なら、カテゴリごとに、最小から最大への縦の線と `CapWidth` · s の端 2 本を記録する。band が 1 画素未満なら、行 G7b と同じく画素列ごとに区間の最小と最大をピラミッドから引き、端のない縦の線にする（4W を超えた数の x の errorbar と同じ）。線は行 G4 の errorbar と同じく 1 本の折れ線にまとめる
    - **カテゴリの x の縦の rule**: 行のあるカテゴリを、分けない層では層の行の区間のカテゴリごとの行の数で、分けた層ではワーカーがセルごとに数えた行の数で決める。分けない層の行の数は、ワーカーが層の行の区間にかかるチャンクを 1 度なめて数える。数え方は、プールのワーカーの数 × カテゴリの数 × 8 B が 33,554,432 B（32 MiB）以下なら行 G7b の「なめ方」と同じ部分の形で、超えたら共有の並びへの不可分の加算である（Issue #798 の決定 12・15・16、Issue #818）。部分の形のセルはカテゴリごとの行の数の 8 B で、部分の数は行 G7b と同じ式で決まる（部分の和が 268,435,456 B（256 MiB）を超えない数を 1 以上、プールのワーカーの数以下、チャンクの数以下に収めた値）。部分の和が 32 MiB 以下の場面だけなので、ワーカーの数とチャンクの数の小さい方になる。部分の仕事は、共有の番号からチャンクを 1 つずつ取り、番号が −1 でない行ごとに自分の部分のカテゴリの数に 1 を足す。最後に終わったワーカーが、作られた部分を足し合わせ、部分を捨てる。整数の和なので、結果は部分の数にも、どの部分がどのチャンクを取ったかにも、足す順にもよらない。仕事は O(N + 部分の数 × カテゴリの数) である。共有の形では、ワーカーの数（チャンクの数以下）の仕事が、同じく共有の番号からチャンクを 1 つずつ取り、番号が −1 でない行ごとに結果のカテゴリの数へ不可分に 1 を足す。部分を作らず、足し合わせもない。仕事は O(N + カテゴリの数) である。カテゴリの列は不変なので、層の計画が 1 回だけ数えて持つ。1 行ごとに共有の並びへ不可分の加算をする形は、カテゴリの少ないとき、ワーカーが同じキャッシュラインを取り合う（Issue #818）。カテゴリが多いときは取り合いがまれで、部分を 0 で埋めて足し合わせる仕事の方が重い。参照機（15 ワーカー）の 1e8 行で、部分の形は 2e5 カテゴリ（部分の和 24,000,000 B）で共有の形の 3.1 倍速く、5e5 カテゴリ（60,000,000 B）で 1.3 倍遅かったので、境目をその間の 32 MiB に置く（15 ワーカーで 279,620 カテゴリまで部分の形。決定 15・16、`docs/benchmarks/r3e1-categorical-x.md`）。band が 1 画素以上なら、行のあるカテゴリの band（dodge なら場所）の真ん中に、パネルの高さいっぱいの線を引く。band が 1 画素未満なら、行のあるカテゴリが入る画素列ごとに 1 本（4W を超えた数の x の縦の rule と同じ）で、行の数の並びの最大のピラミッドから、画素列の区間に行があるかを引く
    - **欠け**: x か色の番号が −1 の行は、どのセルにも入らない。Y（YMin・YMax）が NaN の行は、和にも最小・最大にも入らない。セルに値がなければ、積み上げでは 0、errorbar では描かない
    - **作り直し**: ワーカーの結果は、それを作った列（X・Y・YMin・YMax・色のカテゴリ）の版を持ち、どれかの版が変わったら作り直す。待ちの段で待つ（§4.8 の「索引（行 G5a）」）
    - **計測**（Issue #204）: NativeAOT の Release、1,920 × 1,080、交互に 3 回で、要件 P-1（CPU と GPU の p95 が 8 ms 以下）と比べる。記録は `docs/benchmarks/g5a-position.md`
      - **ワーカー**: カテゴリの x のセルの和を 1e8 行で（色 8 × x 50 と、色 8 × x 1e5）。数の x の累積の列を 1e8 点・8 系列で、x がそろう場合（同じ時刻）とずれる場合（系列ごとに時刻をずらす）の、作る時間とメモリ
      - **フレーム**: 積み上げた bar（カテゴリの x、色 8 × x 50 と 1e5）、積み上げた area（8 系列 × 1.25e7 点、そろう場合）、並べた bar と errorbar（色 8 × x 50）の 1 フレームの CPU と GPU の時間。温まった後の確保 0
  - **Stat**（行 G5b、Issue #214）: ワーカーが Stat の派生の表（§4.3）を作り、層はその表の上の Stat のない層として、Geom のふだんの道で描く。1 フレームの仕事は区切りかセルの数で、行の数によらない。行の数で働くのはワーカーだけである
    - **派生の層**: Stat ごとに、派生の表と、その上の層の形が決まる
      - **bin の bar**: 区切り i・群 k ごとの矩形 [左端, 右端] × [下端, 上端] を、rect の層（色の群で分ける、行 G7c）で描く。time の x では、派生の列（矩形の端、area と step の x）を、time のスケールの列と同じ `long` で持つ（§4.2。`double` では .NET のティックが 128 ずつしか表せない）。度数 0 の区切りの矩形は記録しない（行 G5a の高さ 0 の段と同じ。log の y では下端 0 が有限に写らない）。bin の bar の層の `Width` は null に限り、`Baseline` は 0 に限る（どちらも違えば `ArgumentException`。矩形の幅は区切りの幅で、下端は 0 か積んだ段の端）。区切りの幅は、log と time の x では区切りごとに違うので、棒の幅 1 つの bar では描けない。どの群も同じ区切りなので、Position は Stat の中で当てる（stack と fill は区切りごとに群の順に積み、dodge は区切りを群の数で等分する。積む順・正と負は行 G5a と同じで、度数と密度は負にならない）。矩形の数（区切りの数 × 群の数）は rect の上限 131,072 まで（§5.5.3 の rect）で、超えたら、区切りの数と群の数と上限を書いた `ArgumentException`
      - **bin の area と step**: 区切りの真ん中（x のスケールの空間の真ん中をデータへ戻した値）に、群ごとの値の点を置いた長い形の表（x・y・群）を、area か step の層で描く。area の `Baseline` は 0 に限る（違えば `ArgumentException`。度数は 0 から）。両端に度数 0 の区切りは足さない（ggplot2 の `StatBin` の既定 `pad = FALSE`（`R/stat-bin.R` の `compute_group`）と同じ。`geom_freqpoly` が bin のときに当てる `params$pad <- TRUE`（`R/geom-freqpoly.R`）は取らない）ので、線は最初と最後の区切りの真ん中で終わり、両端の半分の区切りは空く。area の積み上げは行 G5a の数の x の積み上げ（どの群も同じ x なので、和集合は区切りの数）
      - **count と summary の bar**: セルごとの値の長い形の表（カテゴリの x・y・群）を、カテゴリの x の bar の層（行 G7b、Position は行 G5a）で描く。セルに 1 行なので、カテゴリの x の bar の「行の最大」は値そのものになる
      - **summary の errorbar**: セルごとの（カテゴリの x・下端・上端・群）の表を、カテゴリの x の errorbar の層（行 G5a）で描く
    - **bin の仕事**: ワーカーが X の列と色のカテゴリの列をチャンクごとに 1 度なめ（O(N)）、値を x のスケールの空間へ写して区切りの番号を求め、群ごと・区切りごとに数える（整数の数なので、足す順で結果が変わらない）。等間隔の区切りの番号は (v − 始まり) / 刻みの切り捨てで求め、割り算と区切りの端の丸めが違う値（端ちょうどの値）は、端と比べて 1 つ戻すか進める（numpy の `histogram` の補正と同じ）。区切りの端は、列の統計（§3.2）の最小と最大から先に決める。メモリは群の数 × 区切りの数 × 8 B
    - **count の仕事**: x のカテゴリの番号と色のカテゴリの番号を 1 度なめ、セルごとに数える。分けない層も同じく 1 度なめる（カテゴリの列は不変なので、作るのは列を差し替えたときだけ）。数は、決まった数のチャンクの組ごとに 1 つの配列に数えてから合わせる（チャンクごとに配列を作らない。bin の仕事も同じ）
    - **summary の仕事**（`Mean`・`Min`・`Max`・`Custom`）: セルごとに、和と数と最小と最大（`Custom` は `IStat` の状態）を 1 度なめで作る。`Custom` の値は、チャンクの中でセルごとに計数ソートで並べ（そのチャンクに出たセルの数と始まりと、値を散らす）、セルの一続きで `Fold` を呼ぶ。仕事はチャンクの行と出たセルの数で、O(N) である。和と `IStat` の状態は、行 G5a のセルの和と同じく、チャンクを決まった数の組に分けて組ごとに畳み、組の順に合わせる。メモリはセルの数 × (32 B + 状態の大きさ)と、計数ソートの作業の配列（組ごとに、値とセルの番号と出たセル（チャンクの長さ 2^20 × (8 + 4 + 4) B、走る間だけ借りる）と、セルの始まり（セルの数 × 4 B））
    - **quantile の仕事**（radix select）: セルごと・求める順位ごとに、値を順序を保つ整数の鍵（`double` と `float` は符号のビットで並びを直したビット列、整数は最小の値を引いた数）にし、上の 8 ビットから順に絞る
      - 1 段目は、セルごとに鍵の最上位のバイトの 256 区間の度数と、NaN でない値の数 n を数える。n から type 7 の順位（⌊h⌋ + 1 と ⌊h⌋ + 2、h = (n − 1) p）を決め、度数を足して、その順位の値がある区間を選ぶ
      - 2 段目からは、それまでに選んだ上位のバイトと同じ鍵の値だけを、次のバイトの 256 区間で数えて絞る
      - 段の数は値の型のバイト数（`float` 4、`double` 8、`long` 8、`int` 4、`byte` 1）で、最後の段で順位の値が厳密に決まる。type 7 は 2 つの順位の値から補間する
      - メモリはセル × 順位（quantile 1 つにつき 2）× 256 × 8 B = 2 KB ずつで、256 MB を上限にする（quantile 2 つ、順位 4 つなら 32,768 セル）。超えたら、セルの数と順位の数と上限を書いた `ArgumentException`（§4.8）
      - 値を集めてセルごとに並べる形は、メモリがデータと同じ桁になり、要件 P-8 の考え（索引は元の 10 % 以下）に合わない。近似は値が厳密でない（`design-decisions.md`）
    - **作り直し**: 派生の表は、それを作った列の版を持ち、どれかの版が変わったら作り直す（待ちの段で待つ、§4.8）
    - **計測**（Issue #214）: NativeAOT の Release、1,920 × 1,080、3 回で、要件 P-2（構築は 1 GB/s 以上）と P-1（1 フレームの p95 が 8 ms 以下）と比べる。1e9 点の `float`（メモリマップ）のヒストグラム（1 群と 8 群）、count（1e9 行、カテゴリ 50 と 1e5）、summary（1e9 行・カテゴリ 50 の平均・最小・最大と、quantile 2 つ）を作る時間と、それぞれの 1 フレームの CPU と GPU の時間。記録は `docs/benchmarks/g5b-stat.md`
  - **Stat**（行 G5c、Issue #222）: 行 G5b の道に、派生の表を作るワーカーの仕事を 3 つ足す。1 フレームの仕事は `Points` × 群かセルの数で、行の数によらない
    - **派生の層**
      - **density**: 点 x_t（スケールの空間からデータへ戻した値。time の x では行 G5b と同じく `long` の列）と、群ごとの値の長い形の表（x・y・群）を、line か area の層で描く。描かない群（値が少ない群）は表に入れない
      - **smooth**: 同じ形の表（平均の NaN を含む）を line の層で描く
      - **bin 2D**: 数 0 でないセルごとの矩形 [x の左端, 右端] × [y の下端, 上端] とセルの値の列を、数の `FillBy` の rect の層（行 G7c の連続の色）で描く。time の軸の端は `long` の列
    - **density の仕事**
      1. **範囲**: 行 G5b の bin と同じく、列の統計（§3.2）の端が有限ならそれを、±∞ を含むならワーカーが 1 度なめて有限の値の最小と最大を求める（スケールの空間）
      2. **帯域幅**（自動の群があるとき）: 1 度なめで、群ごとに値の数・平均・偏差の平方和と、群の最初の行の値を作る。チャンクごとに平均と偏差の平方和を求め、決まった数の組ごとにチャンクの順に Chan の式で合わせ、組の順に合わせる（和と平方和から引く形は、1e9 行で桁を落とす）。最初の行は、行の番号の最小で選ぶ（組の順によらない）。IQR は行 G5b の quantile の radix select で、群ごとに 0.25 と 0.75 の type 7 の順位（4 つ）を求める。順位の値は列の値で選び、スケールの空間へ写してから補間する（写しは単調なので順位は変わらない）。変換で有限にならない値は、平均・平方和の 1 度なめで数えず、select でも列の値の範囲を変換の定義域で切って（log なら 0 より大きい値の鍵だけ）、n と順位に入れない。段の数は値の型のバイト数（`float` で 4）
      3. **配り**: 1 度なめで、値を群の格子へ線形に配る（§4.1 の手順 2）。格子は群ごとに m 個の double で、行 G5b の bin と同じく決まった数の組ごとに足し、組の順に合わせる
      4. **畳み込みと補間**: 群ごとに核の値を m 個求め、m² 回の積和と補間をする。群をワーカーに分ける（`Points` 4,096 の 256 群で約 4.3e9 回の積和）
      - **なめる回数**: 帯域幅を与え、範囲が統計から決まるなら 1 回（配り）。自動なら、範囲と平方和を合わせた 1 回、radix select の段（`float` で 4 回）、配りの 1 回で、`float` で 6 回
      - **メモリ**: 群 × m × 8 B × 組の数と、quantile の群 × 4 × 2 KB
    - **smooth の仕事**: 窓の下端 x_t − w / 2 と上端 x_t + w / 2 の 2 · `Points` 個を並べて重なりを除き、端の列 e を作る。1 度なめで、行の x（スケールの空間）が入る区間 [e_r, e_r+1) を二分探索で求め、群ごと・区間ごとに y の和と数を足す。窓の最初の端は範囲の下にあるので、x は最初の端以上にある。x が最後の端以上になるのは、範囲が窓より極端に広く to + w / 2 が丸めで to に等しいときで、その行はどの窓にも入らないので数えない。点 t の平均は、窓の下端から上端までの区間の和を数で割った値（区間の累積の差）。厳密で、x の並びによらない。和は決まった数の組ごとにチャンクの順に足し、組の順に合わせる。メモリは群 × 区間の数（2 · `Points` 以下）× 16 B × 組の数
    - **bin 2D の仕事**: X と Y の列を 1 度なめ、それぞれの区切りの番号（行 G5b の補正つき）からセルの番号を求めて数える（行 G5b の count と同じく、決まった数の組ごとの配列）。メモリはセルの数 × 8 B × 組の数（131,072 セルで組 1 つにつき 1 MB）
    - **計測**（Issue #222）: NativeAOT の Release、1,920 × 1,080、3 回で、要件 P-2 と P-1 と比べる。1e9 点の `float`（メモリマップ）の density（1 群と 8 群、帯域幅の自動と数）、smooth（x は `UniformColumn`、y は `float`、1 群）、bin 2D（x と y の `float`、既定の区切りと 300 × 300）を作る時間と、それぞれの 1 フレームの CPU と GPU の時間。記録は `docs/benchmarks/g5c-stat.md`
  - **errorbar**: X は単調非減少。見える要素が 4W 以下なら、要素ごとに YMin から YMax への縦の線と、`CapWidth` · s の幅の端の横線 2 本を記録する。4W を超えたら、画素列ごとに YMin の min から YMax の max への縦の線を記録し、端は描かない。数の色の errorbar（行 R3e4）は画素列ごとにまとめず、見える要素が 131,072 まで要素ごとに 1 色で描く（§4.1 の「線分ごとの色」）。NaN で区切った折れ線にせず、見える要素の記録を層に 1 回の描画で描く（§5.3 の「線分ごとの色」）。カテゴリの x では行ごとに描き、行の総数をコンパイルで 131,072 に抑える（Issue #810 の決定 4）。polar のパネルでは、縦線と端の線を放射線か円の弧として記録する（決定 8）
  - **rule**: 縦の線（X）は X が単調非減少で、見える線が 4W 以下なら線ごとにパネルの高さいっぱいに、4W を超えたら、要素のある画素列ごとに列の中央に 1 本を記録する（境界の二分探索で、列に要素があるかを数える）。横の線（Y）は Y が単調非減少で、同じことを画素の行ごと（4H）に行う。数の色の rule（行 R3e4）は、errorbar と同じく見える要素が 131,072 まで要素ごとに描き、折れ線にせず、見える要素の記録を層に 1 回の描画で描く。カテゴリの x と polar のパネルも errorbar と同じである（Issue #810 の決定 3・4）
  - **segment と rect**: 並びを求めない。要素の総数が 131,072（2^17）以下なら、毎フレームすべての要素を写して記録する（走査と記録は定数で抑えられ、rect の記録で 4 MB。要件 R-1 の「1 フレームの転送は数 MB 以下」は画素の数でなく量の条件なので、上限はパネルの大きさに依らない。パネルの大きさに依ると、ウィンドウを縮めただけで投げることになり、行 G3 の小さい描画先の扱いと逆になる。PR #121 のレビュー、オーナーの決定 2026-10-30）。超えたら、要素の数と上限を書いた `InvalidOperationException`。見える要素だけを数えると毎フレーム全要素の走査になり、不変条件 2 を破るので、総数で決める（Issue #120）。行 R3e3 から、超えた層は下の「行 R3e3 の大きなデータの道」で描き、例外は polar のパネルだけに残る。rect は 2 つの角を写し、小さい方を左上にして `DrawRect` で記録する（reverse と log でも向きによらない）
  - **線のまとめ方**: 定数の色の segment・rule・errorbar の多数の線は、NaN の点で区切った 1 本の折れ線として記録する（§5.1 の欠損の切れ目）。折れ線は 1 本につき 3 回描くので（§5.3）、1 本ずつだと描画の呼び出しが線の数の 3 倍になる。1 本にまとめると、重なった半透明の線は 1 つの形として 1 回だけ塗られる（線の Geom と同じ）。数の色の rule・segment・errorbar（行 R3e4）は、この折れ線にしない。見える要素の記録を層に 1 回の描画で描き、要素を 1 つずつ記録の順に重ねるので、重なった半透明の要素は濃くなる（§4.1 の「線分ごとの色」、§5.3 の「線分ごとの色」、Issue #799 の決定 1・2）
  - **行 R3e3 の大きなデータの道**（Issue #504 の決定 4・6・7）: 要素が 131,072 を超える層を、画面内の要素か密度で描く
    - **対象**: segment と rect の層、数の列で色を付けた bar の層（棒を矩形として載せる。数の x と、カテゴリの x の行ごとの棒）、行 R3e4 の数の色の rule と errorbar の層。カテゴリの x は、point の層の索引と同じ番号の列（`CategoryNumbers`、行 R3e1）を端にする。番号の列は 1 行 4 バイトで、列に 1 つだけ作るので、point の層と共有する。棒の幅は、番号に足す定数である
    - **道の選び方**（決定 7）: 層の要素の数（総数）が 131,072 を超えたら、この道にする。総数で決める理由は、上の segment と rect の上限と同じである。この道の中では、フレームごとに画面内の要素の数を索引で数えた上限で、要素を描くか密度を描くかを決める（point の層の行 R3b1 と同じ考え、§5.5.2）。層は `Draw`（`Auto`・`Elements`・`Density`）を、point の層の `Draw` と同じ形で持つ。前にあったフレームの中の例外（数の x の bar の見える棒、行 R3e4 の rule と errorbar の見える要素）は、層の要素の数で道が決まるのでなくなった
    - **密度の量**（決定 6）: segment はビンの中の線の長さ、rect と bar はビンの中の覆う面積を足す。どちらも行 R3b1 の「広さで正規化する」と同じく、1 物理画素の面積あたりに正規化する。長さと面積は、ビンを 4 つに分けた子の値の和なので、2 × 2 の和でピラミッドに積める
    - **画面内の要素の数え方**: 要素の索引で数える（§3.4 の「要素の索引」）。`Auto` は上限の `CountAtMost` を、`Elements` は正確な `CountExact` を、131,072 と比べる（Issue #504 の決定 12・26）。1e8 要素を 1 軸だけ拡大した画面では、上限が 131,072 を下回らないことがあり、`Auto` は密度のままになる（決定 13）
    - **切り替え**（決定 7・18・26・31）: 層の全系列と全パネルの要素の数の和を、131,072 と比べる。`Auto` は、上限の和が 131,072 を超えたら密度に、0.8 倍以下に下がったら要素に戻す。`Elements` は正確な数で決め、0.8 倍の幅は持たない。上限が 131,072 以下なら数えるまでもなく要素を描き、超えたときだけワーカーが正確に数える。数が出るまでのフレームは、直前の描き方のまま暫定の絵を出す。`Density` はいつも密度を描く。要素が 131,072 以下の層は、`Draw` の値によらず、これまでの道で全部の要素を描く（行 R3e5 から、時間の中のときだけ。下の「塗る画素と記録の時間」）。公開の型は `ElementDraw`（`Auto`・`Elements`・`Density`）で、`PointDraw` とは分ける。しきい値は公開しない
    - **1 つの画面の密度**（決定 28）: 密度は、画面ごとにワーカーが 1 枚の絵として作る。水準ごとのタイルは持たない。絵は、層とパネルごとに 1 枚で、1 物理画素に色（4 バイト）、いちばん上の系列（2 バイト）、数の色の層では値の平均（4 バイト）を持つ。分けた層も 1 枚に重ねるので、GPU へ送る量は系列の数によらず画素の数で決まる
      - 作る仕事（`PicturePainter`）、公開と動かした絵（`ViewPictures`）、送りとヒット（`ViewPicture`）は、何を描いた絵かを知らない。行 R3g の多い線の密度も同じ仕組みを使う（Issue #840）
      - 絵は、画面の幅 64 画素の帯に分けて作る。帯ごとに `CountAtMost` で要素の範囲を集め、要素の量を画素の列ごとの差分として足し、最後に縦の和を取る。1 要素の仕事は、またぐ画素の列の数に比例し、縦の長さによらない。4 列以上にまたがる矩形は、両軸の差分を 16 個足す。segment は、横に長いものが多ければ縦と横を入れ替えて帯を取る。要素の多い帯は区間に分け、決まった順に足し合わせるので、絵はワーカーの数によらず同じになる
      - 量 W は、矩形では画素を覆う面積の和、線では画素の中の長さ × 線の太さの和（どちらも画素 1 つの面積に対する比）である。色の不透明度を a とすると、画素の不透明度は W ≤ 1 なら a · W、W > 1 なら 1 − (1 − a)^W とする。W が 1e-6 以下の画素は描かない。数の色の層の画素の色は、量を重みにした値の平均（Σ w · v ÷ Σ w、決定 16）の色である。値が NaN の要素は足さない。長さか面積が 0 の要素は密度では見えない（決定 17）
      - 線の密度は、破線、端の線、線の幅が隣の画素にはみ出す分を無視する。errorbar は縦線だけを量る（決定 27）
      - 画面が動いている間は、直前の絵を動かして伸縮して描き、その外側を、データの全体を同じ大きさで描いた絵で埋める。全体の絵は、画面が落ち着いた後に作る。作りかけの絵は、画面が動いても最後まで作る。途中でやめるのは、落ち着いた後に作る全体の絵だけである。毎フレーム画面が動く伸びる表でも、これで絵が新しくなる。どちらも暫定で、止まれば必ずその画面の絵に替わる。全体の絵が決定 28 の粗いタイルに当たる。1 枚で足りるので水準を積まず、画面の縦横の比は層を最後に描いた画面のものになる（決定 29 は、索引を作る時の全体の画面の比としていた）
      - 新しい絵のタイルは 1 フレーム 4 MB（`FrameUpload`）までで送る。全部のタイルがそろうまでは前の絵を出す。送っている絵を出すまで、次の絵は受け取らない。受け取って置き換えると、画面か表が毎フレーム変わる間、送り終わる前に次の絵が来て、どの絵も出ないことがある
      - 画素の配列は、使い終えた絵から次の絵へ渡す。描いている絵、送っている絵、作っている絵、全体の絵の 4 枚分までしか取らない。画面がデータの全体と一致し、全体の絵がもうあるときは、作り直さずにその絵を出す
      - 1 枚の絵を同時に作るワーカーは、論理プロセッサの半分までにする。画面が動く間は絵を続けて作るので、全部のワーカーを使うと、フレームのスレッドが空いたプロセッサを待つ（`docs/benchmarks/r3e3-element-density.md`）
    - **画面内の要素を描く**: 画面内の要素も、ワーカーが索引から集める。画面を四方に 25 % ずつ広げた範囲の要素が 131,072 以下なら、その範囲を集め、小さいパンでは読み直さない。要素は行の順に並べ、この道に入らない層と同じ記録で描く。集めるまでは前の絵を出す。x がパネルの外にある errorbar は、端の線がパネルの中へ届いても描かない。この道に入らない層と同じで、集めた範囲の広さによって端の線が出たり消えたりしない
    - **索引ができるまで**（決定 19）: 列から、等しい間隔で取った 64 行ずつの塊を合わせて最大 262,144 要素を読み、量を抜いた割合の逆数倍にして、同じ密度の絵を作る。ワーカーは、この仕事を索引の構築より先に取る。費用は、読んだ標本の約 10 MB の一時メモリと、画面 1 つの絵を作る時間である
    - **索引の数と作り直し**: 索引は、系列ごと、パネルごとに 1 つ持つ。1 つの層の系列は、1 つのパネルに 64 までで、超えたら系列の数を書いた `InvalidOperationException` にする。パネルをまたいでは数えない。パネルは層の要素を分け合い、索引のメモリは要素の数で決まるので、パネルが増えても合計はほとんど増えない。bar の基準線・幅か、既定の幅の元になる x の範囲が変わったら、索引を作り直す。できるまでは前の絵を描く
    - **ヒットテストと選択**（決定 21〜25）: 要素で描くフレームは、描いた全部の要素を調べ、この道に入らない層と同じ距離の決まりで答える。同じ距離なら後の行が勝つ。segment と rule は、要素としては答えない。密度で描くフレームは、カーソルの下の画素を 1 つのビンとして答える（§6.3）。選択は、これまでと同じくワーカーが元の列を全行調べる。強調は、範囲の塗りだけである
    - **polar**: polar のパネルでは、この道を使わず、上の対象の層の 131,072 を超える分は行 R3e3 の前の例外のままにする。要件 G-7 の「1e7 点」は点の数と読み、極座標の密度は新しいパイプラインになる（行 R3e2 の密度と同じ理由、§5.5.2）
  - **塗る画素と記録の時間**（行 R3e5、Issue #829）: 要素の数が 131,072 以下でも、大きい要素が重なると GPU 時間が要件 P-3 を超え、拡大した画面の 131,072 個の細い棒は記録の CPU 時間で超える。そこで、要素を 1 つずつ描くときの時間を予測し、散布図の 1 フレームの時間の和（§5.5.2 の「tick の時間の和」）に足す。和が境目の 14.1 ms 以上なら、時間のいちばん長い層から密度に替える
    - **対象**: rect、数の色の bar、segment、数の色の rule と errorbar で、行ごとに 1 要素を描く層。要素が 131,072 を超えて索引を持つ層は、画面内の要素の数で要素を描くと決まったフレームに、時間を見る。131,072 以下の層は索引を作らず、列から直接、画素と要素を数える。`ElementDraw.Elements` の層も同じに扱う（Issue #829 の決定 1）。64 行以下の層は数えず、上限を付けない（決定 9。全画面の矩形 64 枚で 1.1 ms）。伸びる表（§4.8）の層は、行が 64 以下のときから数える
    - **量**: 要素ごとに、パネルで切り抜いた四角の画素を足す。rect と bar は (幅 + 5.4) × (高さ + 8.3) 画素とする。GPU は縁の画素を 2 × 2 とタイルの単位で処理するので、細い要素は面積だけでは足りず、横に長い要素は縦に長い要素より 1 画素あたりの時間が長い。線は、太さに両側 1 画素ずつを足した四角の面積で、errorbar は端の線 2 本を足す。色の値が NaN の要素と、パネルに触れない要素は、画素に数えない
    - **式**: 層の GPU 時間は「重み × 画素 + 3 ns × 描く要素」、CPU 時間は「10 ns × 読む行 + 45 ns × 描く要素」とする。重みは参照機（要件 §5）で測った次の値である

      | 要素 | 1 画素あたり |
      | --- | --- |
      | rect・bar | 9.1 ps |
      | rule（直交座標） | 20 ps |
      | segment・errorbar（直交座標） | 34 ps |
      | 線（polar） | 67 ps |

      1 フレームの和は $\hat{T}_\Sigma = s\,(1.56 + \sum_i g_i) + \sum_i c_i$ である。$g_i$ は点の層の項（§5.5.2）と要素の層の GPU 時間、$c_i$ は要素の層の CPU 時間、$s$ は `GpuTimeScale` とクロックの比の積である。CPU 時間は GPU のクロックによらないので、$s$ を掛けない。同じ tick のほかの計画の $c_i$ も足す
    - **替わりを抑える**: 点の層と同じである（§5.5.2 の「入れ替わりを抑える」）。時間で密度に替わった層は、その層を要素に戻したときの和が 14.1 ms の 0.8 倍を下回るまで戻らない。要素の層の時間は、見えるビンの密度によらないので、$\rho$ を 4 倍にした和でも同じ値を使う。要素の層はキャッシュの生の点のページを使わないので、予算の空き（§5.5.2 の「入れ替わりを抑える」）は戻りの条件にしない。クロックの比、試しに戻す間、次に試すまでの間も同じ物を使う。要素の数で密度に替わった層は、これまでどおり要素の数の 0.8 倍で戻り、戻るときに時間を新しく見る
    - **数える時**: 数えるのは、データかビューが変わったフレームだけである。131,072 以下の層は、フレームのスレッドが全部の行を 1 回読む（不変条件 2 の範囲）。並べた x を持つ bar・rule・errorbar は、見える行だけを読む。索引を持つ層は、ワーカーが集めた要素（四方に 25 % 広げた範囲）を数える。要素の場所をワーカーが求める層（カテゴリの x の番号、既定の幅の bar の x の範囲）は、場所が分かるまで数えられないので、その間は描かない。場所は、Geom の計画が待つ結果と並べて頼む。1 度分かった後に列の値が変わったら、新しい場所が分かるまで前の場所で数える。密度で描いている間も、画面内の要素の数が 131,072 以下なら、時間を見るために要素を集める
    - **描く絵**: 時間の中の層の記録は、行 R3e5 の前と同じである（Issue #829 の受け入れ条件）。索引を持つ層の線だけは、パネルに画素を持たない要素を記録しない。時間で密度に替わった 131,072 以下の層は、索引がないので、ワーカーが全部の行を読んで密度の絵を作る（上の「索引ができるまで」と同じ道で、割合は 1）
    - **替わる間**: 密度に替わるフレームは、絵ができるまで何かを描く。前の絵を動かしてパネルの半分以上を覆えるなら、その絵を描く。使える絵は、層が時間と数の中で最後に描いた要素と同じか、それより新しい状態の絵である。古い絵は、要素がもう置き換えた行と色なので使わない。伸びる表は毎フレーム行が増え、そのフレームの行の絵が間に合わないので、行の少ない絵も使う（索引を取る層が前のピンの絵を描いて待つのと同じ、§4.8）。だから、伸びる表が要素を描き続けるのは、密度に替わってから最初の絵のタイルがそろうまでである。使える絵がなければ、予測の時間が 14.1 ms の 2 倍未満のときだけ、直前の要素を描き続ける（要素の数だけで替わる層は時間を求めないので、いつも 2 倍未満とみなす）。2 倍以上なら、絵ができるまで層を描かない（決定 8。計測では 5〜6 フレーム、約 0.1 秒）。行 R3e3 は、替わる理由が要素の数のとき、ビューの絵がちょうどできるまで直前の要素を描き続けた。ビューが毎フレーム動く間は絵が追いつかないので、1e7 本の bar の縮小では 99,194 本を 46 フレーム描き続け、そのうち 23 フレームの CPU 時間と GPU 時間の和が 16 ms を超えた。縮小を続ける間は、できた絵が半分を覆わないので、今も要素を描き続けるフレームが残る。1e7 要素の bar と errorbar の拡大は、p95 が 16 ms を超えたままである。密度から戻った直後の、GPU のクロックが低い間に要素を描くためと推定している（クロックは読んでいない。`docs/benchmarks/r3e5-painted-pixels.md`）。戻った直後にもクロックの遅さを予測に入れる形を、行 R3e5 の残りとして試す（決定 7）。131,072 枚の全画面の矩形は 1 フレームで 2 秒を超え、Windows が GPU を止めるので、要素を 1 フレームでも描いてはならない。描いていない間は暫定の印が付く。要素を代わりに描いたフレームの GPU 時間は、クロックの比に使わない。控えている層（§4.8 の「伸びる表」）は、描いている層の選び方と、試しに戻す間・次に試すまでの間の残りを引き継ぐ。そのうえで、自分の要素の数で選び、自分の時間だけで境目を超えたら密度に替える。時間を理由に要素へ戻すことはしない。戻してよいかは 1 フレームの和で決まり、和には、入れ替わるまで描いている層が入るからである。自分の時間だけで戻すと、ほかの層との和で密度になった層が、入れ替わるたびに要素の層として現れ、同じフレームの和で密度に戻される
    - **polar の要素を間引く**（Issue #829 の決定 4）: polar のパネルには密度がない。数の色の rule・errorbar・segment は、層だけの時間 $s\,(1.56 + g / k) + c / k$ が 14.1 ms を下回る、いちばん小さい 2 の累乗 $k$ を選び、行の番号が $k$ で割り切れる要素だけを描く。番号は表の行の番号なので、パンしても同じ要素が残り、$k$ が 2 倍になっても残る要素は前の要素の一部である。$k$ を小さくするのは、小さくした時間が 14.1 ms の 0.8 倍を下回るときだけである。間引いた層の $g / k$ は、クロックの比を取る見積もり（§5.5.2 の「比を取るフレーム」）に入り、ほかの層を替えるための和には入らない（`PointDraw.Points` の層と行 R3e2 の polar の層と同じ扱い）。描いていない要素がヒットに答えることはない。polar のパネルの線は、間引かないときも答えない（§6.3）
      - 円の弧の画素は、半径 ρ、角度の幅 Δ の弧で「ρ · Δ × (太さ + 2) × 1.37」とする。1.37 は、弧を覆う扇が隣と重なる分である
      - 層ごとに $k$ を選ぶので、間引く層が 2 つ以上重なると、和は 14.1 ms を超えることがある。既知の制限として受け入れる（Issue #829 の決定 10）
      - polar の rect と bar（扇形）と、polar の 1 色の segment には、上限を付けない（決定 9。行 R3e5 の残りとしてロードマップに書く）
  - **`IGeom`**: `CustomLayerSpec` の `Learn` は domain を学ぶたびに 1 回、`Record` は記録するたびに 1 回呼ぶ。`Record` はパネルで切り抜かれた `RenderList` に記録し、`GeomFrame` の写し方で画素を求める。呼び出しはレイヤーごとで、点ごとには呼ばない（§4.1）。記録する量を画素の数で抑えるのは実装する側の責任で、XML に書く。呼ぶのは `Render` のスレッドだけで、投げた例外は `Render` からそのまま出る（`IScale` と同じ）。組み込みの Geom も同じ形の internal の実装で、コンパイルはレイヤーの種類によらず 1 つの道で扱う
  - **凡例**（§4.6）: 塗りの Geom（area・band・bar・rect）の見本は、行の高さの正方形を塗りの色で塗る（`DrawRect`）。線の Geom（step・rule・segment・errorbar）は線と同じ見本。`CustomLayerSpec` は線の見本を、行 G7a から系列の色（`GeomFrame.SeriesColor`、§4.1）の太さ 1 で描く（それまでは黒）。text の見本（行 G8）は、層の色の「a」の 1 文字を `LegendSize` で、見本の長さの真ん中・行の真ん中に置く。image の層（行 G9）は見本と行を出さない（数のラスタはカラーバー、§4.6）。見本の色は、コンパイルが決めた色（指定がなければパレットの色）。行 G7c の分けた層は、層の行の代わりにカテゴリの行を出し、連続の色はカラーバーにする（§4.6 の「色の凡例」）
  - **text**（行 G8、Issue #184）: 行ごとに、基準点（x と y を座標系で写した画面の点）にラベルを 1 つ置く。並びは求めない
    - **上限**: プロットのすべての text の層の行の総和（各層の X の列の長さの和。`ColorBy` で分けても分ける前の数）が 4,096 以下なら、毎フレームすべての行を写して記録する。超えたら、層ごとの行の数と和と上限と「多くの点は散布（point の層）で描く」ことを書いた `InvalidOperationException`。総数で決めるのは segment・rect と同じ理由（見える行を数えると、毎フレーム全行の走査になる）である。上限を segment・rect の 131,072 にしないのは、文字列はグリフごとに転送するからで、1 ラベル 8 文字なら 131,072 × 8 × 48 B（グリフの記録、§5.3）= 約 50 MB を毎フレーム送り、要件 R-1 の「1 フレームの転送は数 MB 以下」を破る。4,096 なら同じ 8 文字で約 1.6 MB である（`design-decisions.md`）。層ごとでなくプロットの和で数えるのは、転送の量も整形のキャッシュ（§5.6、プロットに 1 つ）もフレームの総量で決まるからで、層ごとに数えると、text の層が 3 つで 1 フレームの文字列が 8,192 を超え、描くたびに整形し直して確保する（PR #185 のレビュー、オーナーの決定）
    - **文字列を作る時**: カテゴリのラベルは、列が持つ名前をそのまま記録する（確保しない）。数のラベルは、層ごとに行の数の文字列の配列（4,096 以下）を持ち、`Text` の列の版か `Format` が変わったときに全行を書き直す（NaN の行は書かない）。フレームの道では書かない。書き直すフレームは文字列を確保するが、それは定常状態のフレームではない（不変条件 3）
    - **測る**: 横の揃えが `Left` でなければ、記録の段でラベルを `TextEngine.Measure` で測る（整形のキャッシュに当たり、2 回目からは整形も確保もしない）。`TextStyle` の横の揃えは行の束の中だけに当たり、束の左はいつも `Position` にある（§5.6）ので、基準点に当てる点は Geom が測った幅で決める
    - **記録**: 行ごとに基準点 p を求め、p がパネルの矩形の中（端を含む）なら、`Position` = p + (`OffsetX`, −`OffsetY`) · s − a · w · u で `DrawText` する。w は測った束の幅、a は `Left` 0・`Center` 0.5・`Right` 1、u は文字の進む向きの単位ベクトル（`None` は (1, 0)、`Clockwise90` は (0, 1)、`CounterClockwise90` は (0, −1)）である。`TextStyle` は（色、`Size` · s、テーマの書体、`Normal`、`Horizontal`、`Vertical`、`Rotation`、テーマのロケール）で、`Horizontal` は複数行のラベルの行を束の中でそろえる。縦の揃えと回転は `TextStyle` が当てる（回転は、揃えた束を `Position` の周りに回す、§5.6）ので、u の向きに a · w だけ戻すと、回した箱の揃えの点が p に来る。パネルからはみ出す箱は、パネルで切り抜く（`Record` の `RenderList` はパネルで切り抜かれている）
    - **描かない行**: 写した x か y が有限でない行（NaN、log の 0 以下）、カテゴリの番号が −1 の行（x・`Text`・`ColorBy` のどれか）、数のラベルが NaN の行、空のラベル。例外にしない
    - **flip と polar**: 基準点は `GeomFrame.Map` と同じ写し方（flip は画面の向きを入れ替え、polar は伸ばした空間から極座標へ写す、§4.4）で求め、パネルの矩形の中かを同じに確かめる。ずらし・揃え・回転は画面の向きのまま（flip でも文字を回さない）
    - **重なり**: ラベルどうしの重なりは避けない。行の順に描き、後の行が上に乗る（`ColorBy` で分けた層は、行 G7c と同じくカテゴリの番号の順に系列を描き、系列の中は行の順）。ほかのラベルと重ならない位置を探して置く配置（Vega の Label 変換、`packages/vega-label/src/Label.js`）は作らない（`design-decisions.md`）
    - **学習**: x と y の domain は、ほかの Geom と同じく列の統計から、基準点だけで学ぶ。ラベルの箱の大きさは domain に入れないので、端のラベルはパネルで切れることがある。箱を入れると、domain が文字の画素の大きさに依り、パネルの大きさが domain を変え、配置を 2 度やり直すことになる（`design-decisions.md`）
    - **量**: 1 フレームの仕事は text の層の行の和（4,096 以下）で、記録は 4,096 個までの文字列とそのグリフである。1 フレームの文字列の数が整形のキャッシュの上限を超えると、描くたびに追い出した文字列を整形し直して確保するので、キャッシュの上限を 8,192 に上げる（§5.6。4,096 のラベルと、目盛り・凡例・タイトルの文字列が収まる）
    - **計測**: 4,096 個のラベル（8 文字）の 1 フレームの CPU と GPU の時間を、NativeAOT の Release、1,920 × 1,080、交互に 3 回で測り、要件 P-1 の 8 ms と比べる。温まった後の確保 0 も見る（§9 の記録、`docs/benchmarks/g8-text.md`）
  - **image**（行 G9、Issue #196）: ラスタ（§3.7）を `Extent` の矩形に、見えるタイルだけを GPU に置いて描く。1 フレームの仕事と転送は、ラスタの大きさでなく見えるタイルの数で抑えられる
    - **位置のスケール**: image の層を持つプロットの x と y は、linear か time のスケールに限る（画像の矩形がパネルの平行四辺形に写り、タイルを四角 1 つで描ける）。log・symlog・pow・`IScale` は、層の番号とスケールを書いた `ArgumentException`（曲がった軸に画像を描くには画素ごとの逆写像が要る。polar と同じ理由、`design-decisions.md`）
    - **段の選び方**: 画面の 1 画素あたりの元のテクセルの数を、画像の列の向き（flip では画面の縦）で sx、行の向きで sy とし（`Extent` と軸の画素から求める）、段 ℓ = min(最上の段, max(0, ⌊log₂ max(sx, sy)⌋)) を使う。段 ℓ では、s の大きい方の向きで、1 画素あたりのテクセルの数 s / 2^ℓ が 1 以上 2 未満である（テクセルの大きさは 0.5 画素より大きく 1 画素以下で、nearest は最大 2 倍まで間引く。GPU のミップマップの選び方に近い）。もう一方の向きでは、テクセルの数はそれより少なく、テクセルは大きい（sx と sy の比だけ引き伸びる。上限はない）。⌈log₂⌉ にすると、どのテクセルも飛ばさない代わりに、1 : 1 に近いズーム（s ≈ 1.01）で段 1 になり、画面の解像度があるのに 2 × 2 の平均が 2 画素の塊で出る（PR #197 のレビュー、`design-decisions.md`）。拡大（sx, sy < 1）は段 0 を `Interpolation` で読む
    - **見えるタイル**: パネルと画像の矩形の重なりにかかる、段 ℓ のタイル。各向きのテクセルは 1 画素に 2 未満なので、見える範囲の長さ L は 2 × 画素以下で、かかるタイルは ⌊(L − 1) / 256⌋ + 2 枚以下である。1,920 × 1,080 のパネルで、x は L = 3,840 で 16 枚、y は L = 2,160 で 10 枚、最悪 16 × 10 = 160 タイル（`R32_FLOAT` で約 41 MB）で、常駐キャッシュの予算（256 MB）に収まる。image の層が複数あれば予算を分け合い、全画面の数のラスタが 6 層を超えると、見えるタイルが予算を超えて LRU が毎フレーム入れ替わる（そのときは届かない所を粗い段で描き続ける）
    - **送る順と仮の描画**: 最上の段の 1 枚を最初に、次に描く段 ℓ の見えるタイルを画面の真ん中に近い順に、常駐キャッシュへ頼む（§5.2、1 フレーム 4 MB まで）。間の段は頼まない。置いていないタイルの所は、置いてある最も近い上の段のタイルの、その範囲を描く（PR #201 のレビュー）（最上の段は最初のフレームで置くので、いつも何かが描ける）。仮の描画は、ミップマップを作っている途中の段と同じく暫定の表示である（不変条件 4、§8.2 でホストに知らせて描き直す）。行 W1b3 から、ミップマップの更新の間は、そのミップマップのタイルを 1 枚も頼まない。段は上書きの途中なので、送ると半分古い絵が置かれるからである。置いてあるタイルと、その上の段での埋め合わせだけで描く（§4.8、Issue #314 の決定 2・3）
    - **記録**: タイルごとに、`Extent` の座標からタイルの 4 つの角をデータの単位で求め、x と y のスケールで画素へ写し（倍精度、flip は向きを入れ替える、§4.4）、`DrawImage` に記録する（§5.1）。`Origin` と `Extent` の裏返しは、角とテクセルの対応で表す。数のタイルは、色のスケールの変換・domain・中点（diverging）と色の表を、RGBA は前乗算を記録する
    - **量**: 1 フレームの仕事は見えるタイルの数（1,920 × 1,080 で 160 以下）で、ラスタの大きさによらない（不変条件 2）。転送は 1 フレーム 4 MB まで（要件 R-1）。ミップマップを作る仕事（O(N)）はワーカーが行い、フレームは待たない（ヘッドレスは待つ、§4.8）
    - **計測**: 2 万 × 2 万の `float` のラスタ（1.6 GB、メモリマップ）で、ミップマップを作る時間、全体を表示したフレームと、パンとズームの 1 フレームの CPU と GPU の時間と、1 フレームの転送量と、仮の描画が消えるまでのフレームの数（NativeAOT の Release、1,920 × 1,080、交互に 3 回、要件 P-1）。記録は `docs/benchmarks/g9-image.md`
  - **カテゴリの x の line と step**（行 R3e1、Issue #504 の決定 9）: 点を `CategoricalColumn` の番号の順に結び、同じ番号の点は行の順に結ぶ。利用者が順を決めるときは `Column.Categorical(values, categories)` でカテゴリの並びを与える。Vega-Lite（v6.5.0 の `src/compile/mark/mark.ts` 261〜280 行で x で並べ、Vega v6.4.0 の `packages/vega-dataflow/src/Tuple.js` 91〜95 行の `stableCompare` で同じ値は入れた順）と ggplot2（v4.0.3 の `R/geom-path.R` 132〜137 行の `order(PANEL, group, x)`。R の `order` は安定で、同じ値は元の順）と同じ順である
    - 1 つのカテゴリの点はどれも同じ x（band の真ん中）にあるので、カテゴリの中で描くのは行の順の縦の範囲と、カテゴリ k の最後の行から k + 1 の最初の行への線である。そこで行を並べ替えず、ワーカーが系列とカテゴリのセルごとに、行の順で最初・最後・最小・最大の 4 点（M4 と同じ組）を 1 度なめで作る。1 フレームの点はセルの数 × 4 で、行の数によらない。step も同じ最初と最後を使う
    - なめ方は、行 G7b のカテゴリごとの最小・最大の「なめ方」と同じ部分の形である（Issue #798 の決定 1・7）。セルは最初・最後・最小・最大の 4 つの行と 4 つの y の 64 B で、64 B に揃えた並びの 1 つのキャッシュラインに置く。部分の数は、行 G7b と同じく、部分の和が 268,435,456 B（256 MiB） を超えない数を 1 以上、プールのワーカーの数以下に収めた値で、チャンクの数より多くしない（2,097,153 セル以上で 1 つ。Issue #798 の決定 4）。和を足さないので、上限 8 を持たない。部分の仕事は、共有の番号からチャンクを 1 つずつ取り、残りがある間なめる（決定 7）。最後に終わったワーカーが、作られた部分を、今までと同じカテゴリごとの 8 本の並び（結果。画素列ごとにまとめる道のピラミッドが最小と最大の並びを読む）へ合わせ、部分を捨てる。1 つの仕事はチャンクを番号の順に取るので、部分の中の行は上がっていく。最初と最後は行の小さい方と大きい方を残し、同じ値の最小と最大は行の小さい方を残すので、結果は部分の数にも、どの部分がどのチャンクを取ったかにも、終わる順にもよらない。メモリは、結果のセルの数 × 64 B（2^24 セルで 1 GiB）に、仕事の間だけ部分が加わる。部分は和で 268,435,456 B（256 MiB） まで、部分が 1 つならセルの数 × 64 B である（2^24 セルの仕事の間は 2 GiB）
    - 画素より多いカテゴリ（band の幅が 1 画素未満）は、行 G7b の bar と同じく、band の始まりが入る画素列ごとに番号の続くセルをまとめる。続くセルの 4 点をまとめても、最初・最後・最小・最大の 4 点になる。まとめた 4 点の x は画素列の中央（列の左の端 + 0.5）で、カテゴリの x の errorbar・rule と同じである（Issue #800 の決定 4）
    - **NaN の y**（Issue #800 の決定 4、要件 D-7）: M4 と同じく（§5.5.1 の「出力」の `Break`）、最初か最後の y が NaN なら、その点を描かず、そこで線を切る。最小と最大は NaN を除いて選ぶ。行がどれも NaN のカテゴリも線を切る。行のないカテゴリは、線を切らずに飛ばす。step も同じ所で切り、切れ目をまたぐ曲がり角を描かない
    - **ビューのすぐ外**（Issue #800 の決定 4）: ビューの左と右のすぐ外にある、行のあるカテゴリも 1 つずつ描き、線をパネルの端まで届かせる（M4 の範囲の外の点と同じ。§5.5.1）
    - **stat**（Issue #800 の決定 4）: line と step の stat（`Density`・`Smooth` など）は数の x を読むので、カテゴリの x の line・step に stat を付けたら、層の番号と stat を書いた `ArgumentException` にする
    - **色で分けた line と step**（Issue #800 の決定 4）: セルは系列（色のカテゴリ）ごとに x のカテゴリの数だけ持つので、カテゴリの x の bar と同じ上限 nk × nx ≤ 2^24 を掛け、超えたら同じ `ArgumentException` にする（上の「カテゴリで分けた系列」）。セルは 1 つ 64 B（行の `long` 4 つと y の `double` 4 つ）で、上限の 2^24 セルで 1 GiB と、そのピラミッド 3 本（行のあるか・最小・最大）である。行 R3g の `Group` で分けた系列も同じ上限で、系列の数は行のあるものだけを数える
- **ほかの行**: point（散布）は §5.5.2（行 R3a）、カテゴリの x の bar は行 G7b

### 5.6 テキスト

Core はテキストの契約 `ITextBackend` を持ち、バックエンドが実装する。グリフのアトラスと整形のキャッシュは Core の `TextEngine` が持ち、バックエンドは `ITextBackend`（整形・ラスタライズ）と、アトラスのテクスチャの更新だけを行う。`TextEngine` はバックエンドごとに 1 つで、バックエンドが自分の `ITextBackend` で作って `IGpuBackend.Text` に出す。計測（`HeadlessRenderer.MeasureText`）と描画（バックエンドの `Draw`）は同じ `TextEngine` を引くので、同じ文字列を 2 度整形しない。フェイスの番号はバックエンドごとなので、`D3D11Backend.Shared` を 2 つの `HeadlessRenderer` が使っても、キャッシュとアトラスは 1 つである（Issue #103、PR #105 のレビュー）。

- アンチエイリアスはグレースケールだけにする。ClearType は背景を知る必要があり、前乗算アルファで WPF の要素の上に重ねる層では正しく描けない（Microsoft Learn の `DWRITE_TEXT_ANTIALIAS_MODE`: 「ClearType is not suitable for rendering text onto a transparent intermediate bitmap」）

**行 T1 の形**（Issue #103）: 利用者は `RenderList.DrawText` で文字列を記録し（§5.1）、`HeadlessRenderer.MeasureText` で寸法を得る（§7.5）。テキストを使うライブラリの部品（軸・凡例・タイトル）は行 G3 で、T1 の使う側は利用者と `HelloPlot` の見出しである。

```csharp
namespace HyperPlot.Rendering;                // Core

public enum FontWeight { Normal, Bold }
public enum TextAlign { Left, Center, Right }                          // 横の揃え（行の束の中で行ごと）
public enum TextBaseline { Top, Middle, Baseline, Bottom }              // 縦の揃え（行の束に対して）
public enum TextRotation { None, Clockwise90, CounterClockwise90 }

public readonly record struct TextStyle(
    Color Color,
    float Size,                                // 物理画素の em の大きさ。有限で 0 より大きく 512 以下
    string FontFamily = "Segoe UI",
    FontWeight Weight = FontWeight.Normal,
    TextAlign Horizontal = TextAlign.Left,
    TextBaseline Vertical = TextBaseline.Baseline,
    TextRotation Rotation = TextRotation.None,
    string Locale = "en-us");                 // 整形のロケール（DirectWrite が漢字に当てるフォントを選ぶ）

public readonly record struct TextMetrics(float Width, float Height, float Ascent, float Descent);   // 物理画素

public readonly record struct PlacedGlyph(int Face, ushort Glyph, Vector2 Position);   // 最初の行の基準線の始まりから
public readonly record struct TextLine(int FirstGlyph, int GlyphCount, float Width, float Baseline);
public readonly record struct GlyphBox(int Left, int Top, int Width, int Height);   // グリフの原点からの整数の画素

public sealed class ShapedText                // Core が整形のキャッシュに持つ。行 I1c から使い回す
{
    public ShapedText(TextMetrics metrics, PlacedGlyph[] glyphs, TextLine[] lines);
    public ShapedText();                                          // 行 I1c。空の置き場
    public void Set(TextMetrics metrics, ReadOnlySpan<PlacedGlyph> glyphs, ReadOnlySpan<TextLine> lines);   // 行 I1c。写す。足りなければ伸ばす
    public TextMetrics Metrics { get; }
    public ReadOnlySpan<PlacedGlyph> Glyphs { get; }
    public ReadOnlySpan<TextLine> Lines { get; }
}

public sealed class TextEngine               // 整形のキャッシュとアトラスの持ち主。バックエンドごとに 1 つ
{
    public TextEngine(ITextBackend backend);
    public ITextBackend Backend { get; }
    public TextMetrics Measure(string text, in TextStyle style);   // 整形のキャッシュを使う。引数の検査は DrawText と同じ
    public TextMetrics Measure(ReadOnlySpan<char> text, in TextStyle style);   // 行 I1c
    // internal: 整形を引く、グリフをアトラスに引き当てる、書き換えた矩形を読む（バックエンドの Draw が使う）
}

public interface ITextBackend                 // バックエンドが実装する（D3D11 は DirectWrite）
{
    void Shape(ReadOnlySpan<char> text, string fontFamily, float size, FontWeight weight, string locale, ShapedText destination);   // 行 I1c から
    GlyphBox MeasureGlyph(int face, ushort glyph, float size, float phase);            // phase は 0・0.25・0.5・0.75
    void RasterizeGlyph(int face, ushort glyph, float size, float phase, Span<byte> coverage);   // Width · Height バイト
}
```

- **契約**: `Shape` は、文字列をフォント名・大きさ・太さ・ロケールで整形する。ロケールは、DirectWrite のシステムのフォールバックが漢字（Han の統合の範囲）に当てるフォントを選ぶのに使う（"ja-jp" なら日本語のフォント）。OS のカルチャは `InvariantGlobalization` で読めないので、利用者が `TextStyle.Locale` で渡す。結果はグリフの並び（フェイスの番号、グリフの番号、最初の行の基準線の始まりからの位置）と、行ごとの最初のグリフ・数・幅・基準線の位置（最初の行の基準線から下へ測る。最初の行は 0）と、全体の寸法である。行は `\n` で分け、自動の折り返しはしない。見つからないフォント名と、そのフォントにない文字（日本語など）は、バックエンドのシステムのフォールバックに任せる。フェイスの番号はバックエンドが振り、バックエンドの寿命の間は同じフェイスに同じ番号を返す。`MeasureGlyph` と `RasterizeGlyph` は、1 つのグリフを、横の小数の位置 `phase` に置いたときのカバレッジ（1 画素 1 バイト、0〜255）の矩形と中身を返す。揃え・回転・色は整形に入らず、描くときに Core が当てる
- **寸法**: `Width` は行の幅の最大、`Height` は行の高さの和、`Ascent` は最初の行の上から基準線まで、`Descent` は最後の行の基準線から下まで。空の文字列は幅 0 で、高さはフォントの 1 行分
- **整形のキャッシュ**: `TextEngine` は `Shape` の結果を、文字列・フォント名・大きさ・太さ・ロケールで引く表に持つ。2 回目からは整形しない。項目の数の上限は 8,192 で、超えたら最も古く使った項目を捨てる（行 T1 では 4,096。行 G8 で、4,096 のデータのラベルと、軸・凡例・タイトルの文字列が 1 フレームに収まるよう上げた、Issue #184）。1 項目の大きさは、グリフの数 × 16 バイト（`PlacedGlyph`）と行の数 × 16 バイト（`TextLine`）に、配列と表の頭である。行 I1c からは、項目がはじめから 16 グリフと 2 行の場所（288 バイト）を持つ。項目は長さの違う文字列を順に運ぶので、短い文字列を持った項目が長いものを受けるたびに伸びるのを避けるためで、いっぱいのキャッシュで約 2.4 MB である（実装で決めた、Issue #270）。目盛りのラベルはズーム中に変わるが、同じ文字列が繰り返し現れる（§4.6）
- **文字で引くキャッシュ（行 I1c、Issue #266）**: 整形のキャッシュの鍵は、文字列の参照でなく文字の並び（とフォント名・大きさ・太さ・ロケール）にする。表は `HashSet` の span で引く口（`GetAlternateLookup`、鍵の比べ方に span の鍵を足した比較子）で引き、当たれば何も作らない。項目は 8,192 個までの置き場の輪で、各項目は自分の文字の写し（`char` の配列）と `ShapedText` を持つ。外れたら、最も古く使った項目を取り、文字を写し、`ITextBackend.Shape` にその `ShapedText` を渡して書かせる。項目の配列は伸ばすだけで縮めないので、温まった後は、新しい文字列の整形でも Core は確保しない。確保しないのはキャッシュがいっぱいになった後で、それまでは新しい文字列ごとに項目を 1 つ作る（約 570 バイト）。行 R3b1 の Issue #711 から、表の `HashSet` は `TextEngine` を作るときに 8,192 項目の大きさ（素数 8,419、168,432 B）で取り、伸ばさない（§8.5 の決まり 1）。項目（1 つ 568 B、上限 8,192 個で 4,653,056 B）は先に取らず、§8.5 の決まり 3 の初めての費用として名を挙げる。数の軸のラベルはズームで次々に新しくなるのですぐにいっぱいになるが、時刻の軸の時と分のラベル（1,440 通り）のように繰り返すラベルだけでは、新しい日付のたびに項目を作り、いっぱいになるまで長くかかる（実装で測った、Issue #270）。`ITextBackend.Shape` は span を受け、渡された `ShapedText` に `Set` で書く形に変える（行 T1 の文字列を受けて `ShapedText` を返す形は、利用者の実装を含めて使えなくなる。v1 の前の破る変更で、XML ドキュメントと PR に書く）。DirectWrite のバックエンドは、受けた span を固定して `CreateTextLayout` に渡し、グリフを集める配列を使い回す
- **キャッシュに入れない文字列（Issue #378）**: ホバーのツールチップと測定の読みの箱（§6.5）の文字列は、整形のキャッシュに入れない。どちらもフレームごとに新しくなりやすいので、キャッシュに入れると、新しい文字列のたびに、プロットが描く文字列の項目を 1 つ追い出す。それぞれの箱は、自分の `OwnedText`（文字の写し・フォント名・大きさ・太さ・ロケールと、`ShapedText` を 1 つ持つ）に整形し、描画 IR には整形済みの `ShapedText` を付けて記録する（`RenderList` の内部の `DrawText` の重ね）。`TextEngine` は、整形済みの記録ではキャッシュを引かない。`OwnedText` は、文字か整形の鍵が前と違うときだけ整形し直し、配列は最も長い文字列まで伸ばして縮めない。このため、温まった後のホバーのフレームは確保せず、キャッシュの規則（最も古く使った項目を、長さによらず取る）はそのまま残る。1 つの `OwnedText` は 1 つのリストに 1 回だけ記録する（リストは描くまで参照を持つ）。退けた形: ツールチップをキャッシュに入れたまま、収まらない長い文字列に、伸びた項目のうち今のフレームが使っていないものを取らせる形（PR #511 の最初の直し）。項目は短い文字列を持つものが大半なので、ツールチップのたびに短い項目を 1 つ伸ばす（624 バイト）確保は消える。しかし、ホバーだけのフレームのツールチップが、前の全体のフレームの長い文字列の項目を取る。次の全体のフレームでは、それを整形し直すたびに次に描く長い文字列の項目を取るので、長い文字列を全部整形し直す（行 G8 の 4,096 のラベルなら約 4,096 回。コードから導いた数。PR #511 の計測では、この場面の時間は `main` と差が出なかった。Issue #378 の決定）
- **アトラス**: 2,048 × 2,048 の 8 ビット（4 MB）の頁を、Core が CPU に持ち、バックエンドが同じ大きさのテクスチャに写す。グリフの鍵はフェイス・グリフ・大きさ・横の段（0〜3）で、頁の中に棚詰め（高さの近いグリフを横に並べる）で置く。グリフの間に 1 画素の空きを置き、隣のグリフを拾わない。数える単位は `Draw` の 1 回で、各グリフは最後に使われた `Draw` の番号を持つ（`Draw` はフレームの外でも、1 フレームに何度でも呼べるので、`BeginFrame` に結ばない。§5.2）。頁が満ちたら棚を空けるが、今の `Draw` で使ったグリフは動かさない。棚は、その棚のグリフがすべて今の `Draw` で使われていないときだけ空け、空ける棚は、棚のグリフの最後に使われた番号の最大が小さい順に選ぶ。空けた棚のグリフは、次に使うときラスタライズし直す。グリフの記録（アトラスの座標）は置きながら書くので、今の `Draw` のグリフを動かすと、先に書いた命令の座標が古くなるからである。前の `Draw` の描画は発行済みなので、その後に頁を書き換えても、前の描画は前の中身で描かれる（D3D11 の即時コンテキストは命令を順に実行する）。空けられる棚で足りなければ（今の `Draw` のグリフだけで満ちるなら）頁を足し、上限は 8 頁（CPU と GPU にそれぞれ 32 MB）。それも超えたら、何頁要るかを書いた `InvalidOperationException` にする。頁の数は、今の `Draw` のグリフ（置いたものと、まだ置いていないもの）のセルを空の頁に高い順に棚詰めして数え、9 未満なら 9 とする。置き場所は、使っている棚のうち高さがセルの高さ以上で差が max(2, セルの高さ / 4) 以下の最も低い棚、なければ空いた棚のうちセルが入る最も低い棚（セルの高さに切り、残りは空いた棚として下に残す）、なければ頁の最後の棚の下である。空けた棚は隣の空いた棚とつなぎ、頁の最後の棚なら頁の下の空きに戻す。今の `Draw` のグリフが前の `Draw` のグリフの棚に並ぶと、その棚は空けられないので、前の `Draw` のグリフもその棚に残る。インクのないグリフ（空白）は頁に置かず、ないことを覚えて `MeasureGlyph` を 2 度呼ばない。グリフの矩形が頁の一辺以上なら `InvalidOperationException`。大きさの上限 512 画素は、グリフの矩形（em の 2 倍ほど）が 1 頁に収まるためである。書き換えた矩形を頁ごとに覚え（同じ棚に続けて置いたセルは 1 つの矩形にまとめる）、バックエンドは描く前にその矩形だけをテクスチャに送る。テクスチャのない頁（新しい頁と、喪失の後のすべての頁）は、CPU の頁を初めの中身にしてテクスチャを作る。デバイスの喪失の後は、CPU の頁からテクスチャを作り直す（不変条件 10）。グリフの表は、初めから 1,024 個のグリフの場所を持つ（印字できる ASCII の 95 文字を 4 段・2 つの大きさで 760 個）。棚は自分のグリフのリストを持たず、数と最後に置いたグリフだけを持ち、表の各グリフが同じ棚に前に置いたグリフを指す。空けるときはこの連なりを辿る。こうして、表のグリフが 1,024 個以下の間は、空きのある棚に新しいグリフを置いても確保しない（不変条件 3）。1,024 個を超えると表は伸びるが、棚を空けて外した項目の場所は、`Dictionary` が次に足すグリフに使い回す。このため、表が伸びるのは、それまでで最も多くのグリフを持つときだけである。ほかに確保するのは、新しい棚（空いた棚を切って残りを分けるときを含む）と新しい頁を作るとき、1 つの頁の書き換えた矩形の並び（`Page.Dirty`）が 1 回の `Draw` でそれまでより多くの矩形を持つとき、ラスタライズの作業領域がそれまでより大きいグリフを受けるときである。Issue #532 では、止めたホバーの下でホイールを回すと、ビューがずれてツールチップの数字が新しい段で来た。そのとき、表が 90 個目のグリフで伸びて 13,448 B、棚のリストが 65 個目で伸びて 2,072 B を確保した。表の初めの場所は、1 つの `TextEngine`（バックエンドごとに 1 つ）を 92,704 B 大きくする（JIT の Release で、アトラスを作る前後のスレッドのバイトを数えた。PR #635）。表の 1 項目は、同じ棚の前のグリフの鍵 `GlyphSlot.Next`（16 B）を持つ。バックエンドが多く（ウィンドウごとに 1 つ）てこの大きさが問題になれば、`Next` を鍵でなく整数の添字にして、項目を小さくできる
- **画素への合わせ方**: 行の始まり（揃えを当てた後の位置）と基準線は、整数の画素に丸める（⌊x + 0.5⌋）。グリフの横の位置は 1/4 画素に丸め（⌊4x + 0.5⌋ / 4）、整数の部分で置き、小数の部分（0・0.25・0.5・0.75）をアトラスの鍵の段にする。縦は整数の画素。回転したテキストでは、文字の進む向き（画面の縦）に段を当てる。切り抜きと描画先の重なりの外にあるグリフは描かない。原点が重なりから 1 頁の一辺より遠いグリフはアトラスにも置かない（グリフの矩形は原点から 1 頁より遠くに届かない）
- **揃えと回転**: 横の揃えは、行の束の幅の中で行ごとに当てる（Left は 0、Center は (束の幅 − 行の幅) / 2、Right は束の幅 − 行の幅）。縦の揃えは束に当て、`Position` の y が、Top は最初の行の上、Middle は束の高さの真ん中、Baseline は最初の行の基準線、Bottom は最後の行の下になる。回転は揃えを当てた後の束を `Position` の周りに回す。Clockwise90 は文字が上から下へ進み、CounterClockwise90 は下から上へ進む（ふつうの y 軸のタイトル）。グリフは回さずにラスタライズし、置く四角を 90° 回す。90° の倍数なので、画素の格子に乗ったまま描ける
- **描き方（行 T1）**: バックエンドの `Draw` は、`RenderList` の命令を記録の順に描く（折れ線と文字列が混ざっても、後の命令が上に乗る）。描く前に、Core の `TextEngine` が命令の列を段（折れ線 1 本、または同じ頁と切り抜きの続くグリフ）に分ける。文字列の命令ごとに、整形のキャッシュから `ShapedText` を引き（なければ `ITextBackend.Shape`）、各グリフをアトラスに引き当て（なければ `MeasureGlyph` と `RasterizeGlyph` で頁に書く）、グリフの記録を書く。整形とアトラスは描く前にすべて済ませるので、整形やアトラスで失敗した文字列があれば、その `Draw` は何も描かない。バックエンドは段を順に描き、グリフごとに四角を 1 つ描く。ピクセルシェーダはアトラスのカバレッジを読み、前乗算した色に掛けて `ONE`・`INV_SRC_ALPHA` で合成する（折れ線の色の段と同じ式、§5.3）。四角の位置とアトラスの座標は CPU で求め、グリフの記録のバッファに書く（線分と同じく、足りなければ 2 倍。温まった後は確保しない、不変条件 3）
- **DirectWrite**（`HyperPlot.Rendering.D3D11`）: `DWriteCreateFactory` で `IDWriteFactory3`（Windows 10、要件の WPF の範囲は Windows 10 1809 以降）をバックエンドに 1 つ作る
  - 整形: `IDWriteFactory.CreateTextFormat`（フォント名・太さ・大きさ・ロケール）と `CreateTextLayout`（幅と高さの上限は十分大きな値）で配置を作り、`SetWordWrapping(DWRITE_WORD_WRAPPING_NO_WRAP)` で折り返しを切る。グリフは `IDWriteTextLayout::Draw` に自前の `IDWriteTextRenderer` を渡して受け取る。`DrawGlyphRun` は、フォールバックした後のフェイス（`DWRITE_GLYPH_RUN.fontFace`）・グリフの番号・送り幅・ずれを、基準線の始まりの位置と一緒に渡すので、送り幅を足して各グリフの位置にする。左から右の run（`bidiLevel` が偶数）では i 番目のグリフの原点は 始まり + Σ(j < i) 送り幅_j、右から左の run（奇数）では 始まり − Σ(j ≤ i) 送り幅_j である（`dwrite.h` の `DWRITE_GLYPH_RUN.bidiLevel`: 「For right-to-left languages, the text origin is on the right, and text should be drawn to the left」）。ずれ（`glyphOffsets`）の `advanceOffset` は、左から右の run では足し、右から左の run では引く（`dwrite.h` の `DWRITE_GLYPH_OFFSET.advanceOffset`: 「A positive advance offset moves the glyph to the right (in pre-transform coordinates) if the run is left-to-right or to the left if the run is right-to-left」。アラビア語の母音記号はこのずれで置かれる）。`ascenderOffset` はどちらの run でも上向き（「A positive ascender offset moves the glyph up」）なので、下向きの画面の y からは引く。run は、`DWRITE_GLYPH_RUN_DESCRIPTION.textPosition` を `GetLineMetrics` の各行の `length` の累計と比べて行に割り当てる（`baselineOriginY` で分けるより、同じ行の run が同じ行に入ることが確かである）。行の幅はその行の run の送り幅の和（末尾の空白を含む）、行の基準線と高さは `GetLineMetrics` の `baseline` と `height`、全体の幅は行の幅の最大である。フォールバック（日本語を含む）と `\n` の改行は、レイアウトに任せる（`IDWriteTextLayout2::SetFontFallback`: 「If none is specified, the layout uses the system fallback list」）
  - プロセスとスレッド（`.cursor/rules/interop.mdc`: 初めて使う OS の部品の記述）: ファクトリは `DWRITE_FACTORY_TYPE_SHARED` で作る（`dwrite.h` の `DWriteCreateFactory`: 「In most cases it is recommended to use the shared factory object」。プロセスの中でフォントのキャッシュを共有する）。`DWriteCreateFactory` は `dwrite.dll` の普通のエクスポートで、ヘッダとその説明は COM の初期化を求めていない。テストは、`CoInitialize` を呼ばないテストのスレッドで整形とラスタライズが動くことを確かめる。DirectWrite の物は描画のスレッドだけが呼ぶ（`IDWriteTextFormat` は `dwrite.h` に「This object may not be thread-safe」とある）。`IDWriteTextRenderer` のコールバックは、`IDWriteTextLayout::Draw` を呼んだスレッドで、`Draw` の中で同期に呼ばれる
  - 大きさ: DirectWrite は DIP で測るので、物理画素の大きさをそのまま em の大きさに渡し、pixelsPerDip は 1 にする。物理画素と DIP が 1 対 1 になる
  - ラスタライズ: `IDWriteFactory3::CreateGlyphRunAnalysis` に、グリフ 1 つの `DWRITE_GLYPH_RUN`、`DWRITE_RENDERING_MODE1_NATURAL_SYMMETRIC`（縦横ともアンチエイリアス）、`DWRITE_MEASURING_MODE_NATURAL`、`DWRITE_GRID_FIT_MODE_DISABLED`、`DWRITE_TEXT_ANTIALIAS_MODE_GRAYSCALE`、基準線の始まり（`phase`, 0）を渡し、`GetAlphaTextureBounds` と `CreateAlphaTexture` を `DWRITE_TEXTURE_ALIASED_1x1` で呼んで 1 画素 1 バイトを得る。グレースケールで `ALIASED_1x1` が段階のある値を返すことは Microsoft の資料に書かれておらず、Skia の DirectWrite の実装（`SkScalerContext_win_dw.cpp`、https://codereview.chromium.org/2065833002/diff/1/src/ports/SkScalerContext_win_dw.cpp ）が「グレースケールでもこれを使う」と注記して使っているので、§10 の T1 の行のテストが段階を確かめる。グリッドフィットを切るのは、1/4 画素の段が輪郭そのものを動かすことで、格子に合わせる処理と合わないからである。グリッドフィットが小数の位置に効くかは資料に書かれていないので、同じテストが位置 0 と 0.25 のカバレッジの違いを確かめる（違わなければ、横の段の決定をオーナーに問い直す）
  - コールバック: `IDWriteTextRenderer`（`IUnknown` の 3 つ、`IDWritePixelSnapping` の 3 つ、`DrawGlyphRun`・`DrawUnderline`・`DrawStrikethrough`・`DrawInlineObject`、計 10 の入口）は、ネイティブのメモリの構造体の最初の欄に、`[UnmanagedCallersOnly]` の静的な関数の表を指させて作る（`.cursor/rules/interop.mdc`）。`QueryInterface` は `IUnknown`・`IDWritePixelSnapping`・`IDWriteTextRenderer` に答え、`AddRef` と `Release` は数えるだけで、構造体はバックエンドが持つ。`IsPixelSnappingDisabled` は真（位置は Core が丸める）、`GetCurrentTransform` は単位行列、`GetPixelsPerDip` は 1。`DrawGlyphRun` は、`Draw` の `clientDrawingContext` に渡した `GCHandle` から集める先を引く。`DrawGlyphRun` は例外を捕まえ、`E_FAIL` を返す（ネイティブの呼び出しの中で例外を投げない）。ほかの入口はポインタの引数を読み書きするだけで、投げるものを呼ばず確保もしないので、`catch` を持たない（`.cursor/rules/interop.mdc`）。捕まえた例外は集める先に置き、`Draw` が戻った後に、HRESULT からの例外の代わりにそれを投げ直す（`ExceptionDispatchInfo`）。添字の外れやグリフの一覧を伸ばすときの失敗の原因を消さないためである。`DrawUnderline` などは使わないので `S_OK` で何もしない。リポジトリで最初の COM のコールバックである。テストの差し込み口は internal の `DWriteTextBackend.GlyphRunHook` で、`DrawGlyphRun` が `try` の中で最初に呼ぶ
  - フェイスの番号: `IDWriteFontFace` のポインタから番号への表を持ち、初めて見たフェイスに番号を振って `AddRef` する。バックエンドの `Dispose` で `Release` する。ポインタで見分けるのは、同じファクトリが同じフェイスに同じオブジェクトを返す（フォントフェイスのキャッシュ）ことに乗っている。資料はそれを約束していないが、外れても同じフェイスに番号が 2 つ付き、アトラスに同じグリフが 2 度載るだけで、描画は正しい
  - 失敗: DirectWrite の呼び出しが失敗の HRESULT を返したら、呼び出しの名前と HRESULT を書いた `InvalidOperationException`（`HResult` つき）にする。D3D11 のデバイスの喪失とは別で、整形とラスタライズはデバイスを使わない
- テキストは描画のスレッドだけが使う（`RenderList` とバックエンドと同じ、§8.1）。整形のキャッシュとアトラスもそのスレッドのもので、ロックを持たない

### 5.7 シェーダのビルド

- HLSL は `src/HyperPlot.Rendering.D3D11/Shaders/*.hlsl` に置く
- `tools/ShaderGen` が Windows SDK の `fxc.exe` でシェーダモデル 5.0 のバイトコードにし、`Shaders.g.cs`（`ReadOnlySpan<byte>` のプロパティ。アロケーションしない）に書き出す。生成物はリポジトリに入れ、ゲートは生成器を動かさない
- 生成物には元の HLSL の SHA-256 を書き込む。テストで今の HLSL の SHA-256 と比べ、生成し忘れをどの OS のゲートでも見つける。そのテストは Core のテスト（両 OS で回る）に置き、`Shaders.g.cs` と `*.hlsl` をファイルとして読む。場所は、テストの出力のディレクトリから上にたどって `HyperPlot.slnx` のあるディレクトリを見つけ、そこからの相対パスで `src/HyperPlot.Rendering.D3D11/Shaders/` を開く。`[CallerFilePath]` は使わない。CI のビルドは `ContinuousIntegrationBuild` でソースのパスを `/_/` に置き換えるので、そのパスにファイルはない（PR #47 の CI で見つけた）
- `tools/ShaderGen`（Windows で動くコンソール）は、`fxc.exe` を環境変数 `HYPERPLOT_FXC` か、`C:\Program Files (x86)\Windows Kits\10\bin\` の下の最も新しい版の `x64\fxc.exe` から探す。見つからなければ、探した場所を書いて終了コード 1 で終わる。引数は `/T vs_5_0`（か `ps_5_0`）`/E <入口> /O3 /Qstrip_reflect /Qstrip_debug /Qstrip_priv /WX` で、同じ HLSL からは同じバイト列を出す。生成物の中の順は、ファイル名と入口の名前の順である

## 6. インタラクション

対話は、行 I1c（ズーム中のラベルで確保しない、§4.6・§5.6）、I1a（対話の土台、この節の 6.1・6.2・6.3 の場所・6.5 の枠・6.6）、I1b（二次のスケール・ファセット・図、§6.2 の「I1b」）の順に作る。ヒットテストの最近傍は行 I2a、ホバー・クロスヘア・ツールチップと層の合成は行 I2b（Issue #337 の決定 1）、選択は行 I3a、リンクは行 I3b（Issue #364 の決定 1）、注記と注釈は行 I4a、計測は行 I4b である（Issue #266、Issue #382 の決定 1）。

**層と拡張点**（Issue #266、オーナーの指摘: 対話の見た目と操作はアプリの UI/UX で決まるので、拡張点を先に設計する）: 対話は 4 つの層に分け、どの層も公開して差し替えられる。

| 層 | 型 | 役目 | アプリが変えられること |
| --- | --- | --- | --- |
| 1. 入力 | `PointerEvent`・`WheelEvent`・`KeyEvent`・`GestureEvent`（§6.1） | ホストが OS の入力を変えて渡す | 渡す入力を選ぶ。`PlotEngine` が処理しなかった入力は、ホストへ返る |
| 2. 割り当て | `InputBindings`（§6.5） | 入力の形（ボタン・修飾キー・場所）から、ツールかコマンドを選ぶ | 項目を消す・足す・差し替える。空にすれば対話を止められる |
| 3. ツール | `IPlotTool`（§6.5） | ドラッグの間などの状態を持ち、操作の API を呼ぶ。重ねて描ける | 自前のツールを足す。組み込みのツールを外す |
| 4. ビューの操作の API | `PlotEngine.Views`（§6.2） | ズーム・パン・矩形へ・全体表示・戻る・進む。制約と通知を通す | ボタンやメニューから呼ぶ。制約（`IViewConstraint`）を足す。`ViewChanged` を受ける |

組み込みのツールも 4 の API だけを使い、層を飛ばさない。アプリが UI を自前で作っても（ツールバーのボタン、右クリックのメニュー）、組み込みと同じ規則（原点の付け直し、制約、履歴、通知）で動く。ポインタの下の場所（`HitArea`、§6.3）も公開し、アプリが自分のメニューや表示に使える。

**テストのしやすさ**（Issue #266、オーナーの指摘: 対話はテストしにくいので先に設計で考える）は §6.6 にまとめる。

### 6.1 入力のモデル

ホストは OS・UI フレームワークの入力を、デバイスの画素の座標と `TimeProvider` の時刻を持つイベントに変えて渡す。どれも確保しない `readonly struct` で、`PlotEngine` の `OnPointer(in PointerEvent)`・`OnWheel(in WheelEvent)`・`OnKey(in KeyEvent)`・`OnGesture(in GestureEvent)` に渡す（行 I1a）。戻り値は、`PlotEngine` がその入力を使ったかで、使わなかった入力（割り当てのないキー、対話を止めたプロットのホイール）はホストが親の要素へ回せる。ボタンを押した入力は、そのボタン・修飾キー・場所に合うドラッグかクリックの割り当てがあるときだけ使ったとし、その押下に続く移動と離しも同じ（ツールが掴まずに `Handled` を返した後の移動も含む。行 I1a の実装、PR #275 のレビュー）。

| 型 | 中身 |
| --- | --- |
| `PointerEvent` | 種類（`Move`・`Down`・`Up`・`Cancel`。行 I2b から `Leave`: ポインタが描画先の外へ出た）、位置（デバイスの画素、描画先の左上が原点の `Vector2`）、変わったボタン（`Left`・`Right`・`Middle`・`X1`・`X2`）、押されているボタンの組、修飾キー（`Shift`・`Control`・`Alt`・`Meta` の組）、ポインタの種類（`Mouse`・`Pen`・`Touch`）、時刻 |
| `WheelEvent` | 位置、縦と横の量（目盛りの数、`double`。1 が 1 目盛りで、WPF の `Delta` / 120。高分解能のホイールは端数）、修飾キー、時刻 |
| `KeyEvent` | 種類（`Down`・`Up`）、キー（自前の列挙 `PlotKey`。矢印、`Plus`・`Minus`、`Home`、`Escape`、`BrowserBack`・`BrowserForward`、英字と数字）、修飾キー、繰り返しか、時刻 |
| `GestureEvent` | 種類（`Pinch`・`Scroll`）、位置、ピンチの倍率（前のイベントからの比）、スクロールの量（画素）、時刻。ホストが渡せるときだけ（要件 I-8） |

- 時刻は `TimeProvider.GetTimestamp()` の値で、ホストがイベントを受けたときに付ける。ダブルクリックとホイールのまとまり（§6.2 の履歴）は、イベントの時刻で決める。ホストの OS のダブルクリックの判定（WPF の `ClickCount`）は使わず、`PlotEngine` が時刻と距離で決める（`DoubleClickTime` 既定 500 ms、`DoubleClickDistance` 既定 2 DIP。どちらも Windows の既定の `GetDoubleClickTime` 500 ms と `SM_CXDOUBLECLK` の 4 画素の矩形（最初のクリックから左右に 2 画素）に合わせた。この機械で読んだ値も同じ）。どのホストでも、記録した入力の再生（§6.6）でも同じに判定するためである
- 慣性スクロールは自前で作らない。ホストが慣性を付けた `GestureEvent` の `Scroll` を続けて渡せば、そのまま受ける（要件 I-8）
- 入力は、呼んだスレッド（ホストの UI のスレッド）でその場で処理する（ツールを進め、ビューを変え、要るフレームを要求する）。`PlotEngine` は作ったスレッドだけから呼び、ほかのスレッドからの呼び出しは `InvalidOperationException` にする（WPF の `Dispatcher` の検査と同じ形、Issue #266）。入力やコードの呼び出しが別のスレッドから来る不具合は、アプリの側で見つけにくいので、その場で分かるようにする
- 入力の列はそのまま記録・再生できる（要件 I-9、§6.6）
- **WPF の変換（行 W1a、Issue #282）**: `HyperPlotView`（§7.2）が WPF のイベントを次のように変える。位置は DIP からデバイスの画素に直し（§7.2 の DPI）、時刻はイベントを受けたときのエンジンの `TimeProvider` の値である
  - `MouseLeave` は `PointerEventKind.Leave` にする（行 I2b。エンジンはホバーを空にする、§7.2）
  - マウスとペンはポインタ（`PointerKind` の `Mouse`・`Pen`）。ペンは、WPF がマウスのイベントにしたもの（`StylusDevice` のあるもの）を `Pen` で渡す。ボタンを押したらポインタをキャプチャし、ドラッグ中にコントロールの外へ出ても追う。キャプチャを失ったら（`LostMouseCapture`）`Cancel` を渡す
  - 1 本指のタッチはポインタ（`Touch`）。`TouchDown`・`TouchMove`・`TouchUp` は `Handled` にして、WPF がそのタッチからマウスのイベントを作らないようにする（Manipulation は届く）。2 本目の指が触れたら、1 本目のポインタに `Cancel` を渡し、指が 1 本に戻るまで、WPF の Manipulation の倍率と移動から `GestureEvent` の `Pinch`・`Scroll` を作る。慣性は WPF の Manipulation のものをそのまま渡す
  - ホイールは `Delta / 120` を縦の目盛りの数にする。横のホイール（タッチパッドの横スクロール）は WPF にイベントがないので、`HwndSource` のフックで `WM_MOUSEHWHEEL` を受けて横の量にする
  - `HyperPlotView` は `Focusable` で、押したときにフォーカスを取る。キーはフォーカスがある間だけ受け、Tab でも入れる。`PlotEngine` が使わなかった入力は `Handled` にせず、親の要素へ回す

### 6.2 ビューの操作

- 各パネルはビューを持つ。2D は x と y のビュー範囲（スケールの空間の原点と差の組、§3.6。軸ごとに `long` の原点と、下端と上端の `double` の差）、3D（§13.8）は x・y・z の軸の範囲とカメラ（方位角・仰角・射影。射影は透視の視野角か正射影）で、`PanelView3D` と `Camera3D` で表す（行 K1、§13.2 の「行 K1」、Issue #509 の決定 4）。注視点はいつも軸の箱の中心、カメラの距離はいつも視野角から決め、どちらもビューの値に持たない。3D のズーム・パン・`SetView` は x・y・z の範囲を 2D と同じ `ViewRange` の意味で変え（履歴とリンクも同じ）、軸の箱は画面に固定する。回転と決まった視点はカメラを動かす。カメラの距離は軸の箱が画面に収まるように視野角から決め、利用者の操作でも `SetView` でも距離だけを変えることはない。3D に矩形ズームはない（Issue #470 の決定 10・11・16）。公開の型はビューの種類を 1 つの抽象（`PanelView`）で表し、2D の範囲だけを前提にしない（不変条件 12）
- **ビューの型（行 I1a）**: 抽象の `PanelView` と、2D の `PanelView2D`（x と y の `ViewRange`）。`ViewRange` は公開の値の型で、`long` の原点と、下端と上端の `double` の差を持つ（internal の `ScaleRange` と同じ値で、原点の選び方と付け直しは同じ 1 つの関数、§4.8）。口は 4 つ: 原点と差を直に受けるコンストラクタ `ViewRange(long origin, double lower, double upper)`、原点と差を読む `Origin`・`Lower`・`Upper`、値から作る `FromValues(double low, double high)` と `FromValues(long low, long high)`（原点を low、差を 0 と high − low にする。time の軸の ns や整数の軸の値は `double` の 2^53 を超えるので、`long` の口がないとコードから正確に置けない）、値に戻す `LowValue`・`HighValue`（`double` に丸める）。作る口は端も幅も確かめず、端が有限でない範囲と同じく、幅が `double` で有限でない範囲も使う口（`SetView`・`Set2D`・`Select`）が `ArgumentException` で断る（§4.8 の「範囲の幅」）。原点と差を読んで渡し直せば、往復で値が落ちない（PR #267 のレビュー）。パネルは `PanelId`（プロットの番号とパネルの番号。1 枚の図はプロット 0、ファセットのないプロットはパネル 0）で指す
- **ビューと domain**（行 I1a）: ビュー範囲は `PlotEngine` が持ち、スケールの domain より優先する。ビューのある軸は、ビューの範囲をそのまま描く（nice も `Zero` も当てない。目盛りはビューの範囲から選ぶ、§4.6）。最初のビューと全体表示は、仕様が今描く domain（与えた値か、学んで nice を当てた値）である。新しい仕様を渡したとき、位置のスケールの写像が同じなら（§4.8 の「スケール」の段が起きなければ）ビューと履歴を残す。写像が変われば（domain を与え直した、log に変えた、flip した）、ビューも履歴も捨てて全体表示に戻し、理由 `Spec` の `ViewChanged` を出す。データの追加（列の版の変化）ではビューを動かさない。追記（§3.5）で行が増えたときは、ビューのない軸だけが動く（次の「追従」）
- **追従**（行 C4b、Issue #835 の決定 7・8・11〜14、Issue #858）: ビューのない軸は、データに付いて動く。何も設定しなければ、学び直した domain（スケールに `Nice` があれば nice を当てた値）に広がる
  - 操作した軸だけが止まる。x だけのズームやパンは x を止め、y は追従を続ける。リセットか、履歴でビューのなかった状態に戻ると、また追従する。時間がたっても勝手には戻らない
  - x の追従は 3 つから選ぶ: 全体（`XFollow.Full`、既定）、直近の幅（`XFollow.LatestWidth(width)`、x の単位）、直近の行数（`XFollow.LatestRows(rows)`）。`ViewOperations.SetFollow(follow, plot)` でプロットごとに決める。リセットは、ここで決めた範囲に戻る。止まっている x は、設定を変えても動かない
    - 直近の幅は `[x の最大 − width, x の最大]`、直近の行数は最後の `rows` 行の x の最小から最大まで。どちらも nice を当てない（当てると窓の幅が変わり、右端にデータのない所が空く）。データが幅より短いうちも、窓の幅は `width` のままにする（決定 26）
    - 整数と日時の x は `long` のまま引き算し、2^53 を超えても丸めない。変換のあるスケールでは、データの空間で引いてから写す。log で `最大 − width` が 0 以下になるときは、データの下端から描く
    - 行は表の行で数える（ファセットのパネルごとには数えない、決定 26）。ファセットで x が自由なら、直近の幅はパネルごとの x から取り、直近の行数は、表の最後の `rows` 行の x の最小から、そのパネルの x の最大までを描く。パネルの行がどれもそれより前で終わっていれば、この範囲は空なので、そのパネルの最後の `rows` 行を描く（決定 31）
    - 二次の x は、自分の全体の範囲の中で、主の x と同じ割合を描く。二次だけを別に設定する口はない（決定 26）
    - domain を与えた x、バンドの x、polar の角度、2 行に満たない表は、直近の端を持たないので全体を描く。3D（§13）のプロットも全体を描く（Issue #509 の決定 51）
    - 追記で並びの崩れた x の直近の行数は、範囲を LOD のバケットから読む。フレームごとに行を走査しない
  - y は、`Constraints` に `AutoRangeY` があれば、今描いている x の範囲に入る行に合わせる（nice と `Zero` は y のスケールのとおりに当てる）。なければ全部の行の範囲を描く
    - 描いている x とは、直近を追う間はその窓、x にビューがあればそのビューである。x を止めた後や、履歴やリンクで x だけにビューが付いたときも、y は画面にある行に合い、最新の行には合わない。ビューの中に新しい行が入れば、y はそれにも合う。二次の y は、主の y と同じ割合で動く
    - 範囲に値のある行がなければ、前の y を残す。読めるピラミッドがない形（下の「Y の自動範囲」）も同じである
    - 例外: ファセットのプロット、polar、3D（Issue #509 の決定 51）では、ビューのない y を合わせない。全部の行の範囲を描く。ファセットのパネルの行は列の一部で、ピラミッドはその範囲に答えない。polar の半径と角度は、全部の行の範囲で写す（決定 29）
    - domain を与えた y も合わせず、その domain を描く
  - y だけの操作は、x の追従を止めない（決定 12）。`AutoRangeY` がなければ、y は操作した範囲で止まる。あれば、y はどう動かしても x の範囲の行に合い直すので、y だけのホイールやパンは何も変えず、y も追従を続ける
  - 行の増える表では、x だけの操作も、両方の軸の操作も、`AutoRangeY` が合わせた y にはビューを作らない。作ると、後から x のビューに入った行に y が合わない（決定 30）。操作した後の x に行が 1 つもなくても（最新の行の先や、行の間の隙間）、y にはビューを作らず、最後に合わせた範囲のまま、行が届くのを待つ。y に前からビューがあれば、これまでどおり、その操作のときの行に合わせたビューになる。行の増えない表では、合わせた y はビューになる（行 I1a のまま）
  - `StopFollowing(panel, axes)` は、軸を今の範囲で止める。`SetView` に今のビューを渡しても、値の変わらない軸はビューを持たないままなので、止めるにはこの口が要る。`IsFollowing(panel, axes)` は、軸が全部追従しているかを返す（決定 25）
    - 主の軸を止めると、二次の軸も一緒に止める。パネルの中のパンと同じである。`X2` か `Y2` だけを渡せば、二次だけを止める
  - 追従で動いた分は、`ViewChanged` を出さず、リンク先に送らず、履歴に積まない
  - 確保（要件 P-9）: 直近の幅では、窓がデータで埋まるまで、描く画素列がフレームごとに増え、描く道の配列が 2 倍ずつ伸びる。この間のフレームは、初めてのビューを描く、温まる前のフレーム（§8.5）として扱う（決定 28）。窓が埋まった後は伸びない。計測は `docs/benchmarks/c4a-append.md` の「直近だけの表示」にある
- **全体表示の範囲**（行 C4b、Issue #835 の決定 13）: 全部のデータの範囲（スケールに `Nice` があれば nice を当てた値、与えた domain があればその値）を、ビューのある軸でも、学び直すたびに求める。直近を追う間も、これは全部のデータの範囲である。`PlotEngine.FullRange(panel, axis)` が軸ごとに確保なしで返す
  - 変わったら、`FullRangeChanged` をフレームの描画の後に 1 回だけ出す。いくつのパネルと軸が変わっても、1 フレームに 1 回である。最初のフレームも出す（決定 25）
  - nice は今のパネルの大きさで選ぶ。リセットするとラベルの幅でパネルの大きさが変わり、わずかに違う範囲になりうる
  - リセットの補間は、いつも、そのフレームの範囲（全体か直近）へ向かう。行 I1a では、ビューのある間に列の版が変わると全体表示の範囲が分からず、補間を省いていた。この扱いはなくした
- **ビューの操作の API（行 I1a）**: `PlotEngine.Views`（`ViewOperations`）が持つ。入力のツールも、アプリのコードも、これだけを呼ぶ
  - `ZoomAt(panel, pixel, factor, axes)`: 画素の位置を中心に、`factor` 倍に拡大する（1 より大きいと拡大）。`axes` は `X`・`Y`・`Both`（`ViewAxes`。行 I1b が `X2`・`Y2`・`All` を、行 K1 が `Z` を足す。下の「行 I1b の実装で決めたこと」と §13.8 の「行 K1 の操作」）
    - 止まった画素で続けるズーム（Issue #633）: 前の `ZoomAt` と同じパネルの同じ画素で、ビューが前の `ZoomAt` の残したままなら、前のズームの画素の割合（各スケールの、範囲の中の位置）をそのまま使う。ズームで目盛りのラベルの幅が変わると、次のフレームの配置でパネルの矩形が動き、止まったポインタの割合も変わる。割合を毎回読み直すと、同じ数だけ内と外に回したとき幅は戻るが、位置がずれていった（1,000 点の線、y を [0, 100] にして 5 往復で、幅 1,000 の x が 4.88 ずれた）。割合を保つと中心の値が動かないので、倍率 f と 1/f の往復で元のビューに戻る。画素が変わったか、ビューがほかの理由（パン・ほかの操作・履歴・リンク・コードの `SetView`）で変わったか、`Resize` か `SetPlot`・`SetFigure` があれば（ビューを残す仕様の渡し直しも、題などで配置を動かしうる。PR #645 のレビュー）、今の配置から割合を読み直す。画素は厳密に比べる。WPF のホストは `GetPosition` の DIP に DPI の倍率を掛けるだけ（`InputTranslator.ToPixels`）なので、同じ DIP は同じ画素の値になる
  - `Pan(panel, pixels, axes)`: 画素の量だけ動かす（ポインタの向きにデータが付いて動く向き）
  - `ZoomToRect(panel, rect)`: 画素の矩形をビューにする
  - `SetView(panel, view)`: ビューを直に置く（要件 I-9）。範囲の端が有限でない、下端が上端より小さくない、幅が `double` で有限でないときは `ArgumentException`（§4.8 の「範囲の幅」）
  - `Reset(panel)`・`ResetAll()`: 全体表示
  - `Back()`・`Forward()` と `CanGoBack`・`CanGoForward`: 履歴
  - `BeginGesture()`・`EndGesture()`: 間の変化を履歴の 1 つにまとめる（ドラッグのツールが使う）
  - `Rotate(panel, pixels)`（行 K1）: 3D のパネルのカメラを、画素の量だけターンテーブルで回す（§13.8 の「行 K1 の操作」）。2D のパネルには `ArgumentException`。3D のパネルでは、`ZoomAt` は箱の中心を中心にし、`Pan` は画面の向きを x・y・z の範囲の移動に写し、`ZoomToRect` は `ArgumentException` を投げる（同じ項）
  - 各操作は、アニメーションの有無を引数で選べる（既定は下の「アニメーション」の項のとおり）
- **制約（行 I1a）**: ビューが変わる前に、提案されたビューを `PlotEngine.Constraints` の `IViewConstraint` に順に通す。提案は `ViewProposal`（エンジンが 1 つ持って使い回すので、読むのも直すのも確保しない）で、各制約は `TryGet2D` で読み、`Set2D`（`SetView` と同じ検査で `ArgumentException`）で直すか、偽を返して変化を止める（`bool Constrain(ViewProposal proposal)`。範囲を `ref` で直に受ける形にすると契約が 2D の型を出すので、不変条件 12 のとおり提案の型で包んだ。行 I1a の実装、Issue #274）。止めたらビューは変わらず、通知もしない。アプリの制約の例: ズームの上限と下限、動かせる範囲、片方の軸の固定。ズームの限界（範囲の幅の下限: パネルの境界が狭義に増加する幅、§4.8 の狭い domain。上限: 幅が `double` で有限、§4.8 の「範囲の幅」、Issue #403。どちらの端も有限。パン・ズーム・矩形ズーム・アニメーションの補間・二次のスケールの追従の範囲がこれを通る）は、アプリの制約の後に必ず通し、外せない（M4 の境界が壊れないため）。外せず設定もないので、公開の型にしない（内部の制約。実装で決めた、Issue #274）。`AutoRangeY`（Y の自動範囲、`new AutoRangeY(engine)`）は既定で入らず、アプリが足す
- **Y の自動範囲**: X のビュー範囲が変わったら、見えている X の区間の Y の min / max をピラミッドの問い合わせ（§3.3）で求めて Y の範囲にする（オプション。行 I1a の `AutoRangeY` 制約）。O(log N) で済む。範囲は、最初のパネルの line・step・area の層（area は `Baseline` も含める）の、x の両端の間の行の Y のピラミッドの最小と最大の和を、y のスケールの空間に写したもの。x に変換のあるスケール、Stat の層、分けた層、行のない区間では前の Y を残す（行 I1a の実装、Issue #274）。見つけた Y の幅が `double` で有限でないときも、前の Y を残す（§4.8 の「範囲の幅」、Issue #403）。区間の値が 1 つ（v）だけなら、学習した domain と同じく、スケールの空間で v ± 0.5 にする（§4.2、行 C4b）。前の Y を残すと、平らな信号が画面の外に出るからである。二次のスケールの層は数えない。ビューのない y も、描いている x の行に合わせる（上の「追従」、行 C4b）
- **通知（行 I1a）**: ビューが変わったら、`ViewChanged`（パネル、新しいビュー、理由: `Input`・`Code`・`History`・`Link`・`Spec`）を 1 回出す。引数は構造体 `ViewChange` で、入力の経路で確保しない（`in` で受けるデリゲートの型 `ViewChangedHandler`）。ビューは `TryGet2D` で確保なしに読め、抽象の `View`（`PanelView`）は読んだときに作る。行 K1 から、3D のパネルのビューは `TryGet3D`（x・y・z の範囲とカメラ）で確保なしに読み、3D のパネルでは `TryGet2D` が偽を返す。制約の `ViewProposal` も同じく `TryGet3D`・`Set3D` を持つ（§13.2 の「行 K1」、Issue #509 の決定 4）。アニメーションするときは、補間の途中の値ではなく、行き先のビューで 1 回出す。今描いている途中の値は `PlotEngine.CurrentView(panel)` で読める
- **履歴（行 I1a）**: ズームの履歴（戻る・進む）はビュー範囲のスタックで持つ（要件 I-1）。積む単位は操作のひとまとまり: ドラッグは 1 回（`BeginGesture` から `EndGesture` まで）、矩形ズームは 1 回、全体表示は 1 回、ホイールは続けて回した間（前の目盛りから `WheelGroupGap` 既定 300 ms 空くまで）を 1 回、コードの `SetView` は 1 回。深さは `HistoryDepth`（既定 100）で、超えたら古いものから捨てる。戻った後に新しい操作をすると、進む側を捨てる。履歴はパネルごとでなくプロットごとに 1 本で、1 つの項目はそのプロットの全パネルのビューを持つ（ファセットで共有する軸を一緒に戻すため、I1b）。3D のパネルのビューは x・y・z の範囲とカメラで、回転も 1 つの項目になる（行 K1、§13.8 の「行 K1 の履歴とリンク」）
- **アニメーション（行 I1a）**: ホイールのズーム、矩形ズーム、全体表示、戻る・進む、キーボードのズームは、`ZoomAnimation`（既定 150 ms、0 でなし）で補間する。補間は軸ごとに下端と上端を、`TimeProvider` の時刻で 3 次の減速（1 − (1 − t)³）で動かす。パンと軸のドラッグはポインタにそのまま付ける。補間の途中に次の操作が来たら、行き先から続ける（ホイールを続けて回すと、倍率が積み重なる）。新しい補間の起点は、その操作の時刻まで進めた今のビューで、前のフレームで描いた値ではない（そうしないと、1 フレームごとに回すホイールで補間が毎回 t = 0 から始め直し、回している間ビューが動かない。行 I1a の計測で見つけた、Issue #274）。慣性は自前で作らない（§6.1）。行 K1 の 3D のパネルでは、決まった視点・全体表示・戻る・進むでカメラも補間し、方位角は短い向きに回して終わりに行き先の値を置く（§13.8 の「カメラの補間」、Issue #509 の決定 29）
- **フレームの要求（行 I1a）**: ビューが変わるか、ツールが重ねて描くものを変えたら、`FrameRequested` を 1 回出す。ホストが `RenderFrame()` を呼ぶまでに何度変わっても 1 回である。アニメーションの間は、`RenderFrame` の終わりに次のフレームを要求する（§7.1）
- **二次のスケール**（行 G6a の `ScaleX2`・`ScaleY2`）へのズームとパン（行 I1b、Issue #266）: パネルの中の操作は、主と二次の両方を同じ割合で動かす。中心は、それぞれの範囲の中で同じ割合の位置（画素の位置から決まる）で、倍率も同じである。こうすると、2 本の線の重なり方が変わらない。軸の上のドラッグとホイールは、その軸（主か二次）だけを動かす。主の軸の変換の軸（`WithSecondaryAxis`）は主に従うので、自分のビューを持たない
- **ファセット**（行 I1b）: 共有している軸（`Fixed` の x と y、`FreeX` の y、`FreeY` の x、§4.5）は、あるパネルで動かすと、その軸を共有するパネルもすべて一緒に動く（1 つのビュー範囲を共有する）。自由な軸は、そのパネルだけが動く。行 G6b の「共有の軸は外側のパネルだけに描く」と合う
- **図**（行 I1b）: ポインタを押したとき、その下のプロットをドラッグの間の相手にし、離すまで変えない。ホイールはカーソルの下のプロットに送り、キーボードは最後に操作したパネル（そのプロットの中の）に送る。各プロットのビューと履歴は独立で、プロットの間のリンクは行 I3b（§6.4 の「リンク」）である。リンクで動いたプロットは、自分の履歴に積まない
- **原点の付け直し**（行 D2 の規則、使うのは行 I1）: パン・ズーム・履歴の移動・リンクの共有でビュー範囲が変わるたびに、§3.6 のとおり 原点 += ⌊下端の差⌋、差 −= ⌊下端の差⌋ と付け直す。ズームの中心（カーソルの位置）も同じ原点の差で計算する。リンクしたパネルは、原点と差の組をそのまま渡す。カーソルの位置をスケールの空間へ戻す（§6.3）ときも、原点と差の組で返す
- **band の軸と polar**（行 I1b）: band の軸（行 G7b）のビューは、カテゴリの番号の空間（0 から n）の範囲で、ズームとパンはこの範囲を動かす。範囲の外のカテゴリは描かず、ラベルの間引き（§4.6 のカテゴリの軸）は見える範囲に当てる。polar（行 G11）は、半径の軸だけをズームとパンで動かし、θ は全周のまま（Plotly の polar の半径の軸と同じ）。polar の θ は組み込みのツールが動かさず、`SetView` は全周と違う θ の範囲を `ArgumentException` にする（行 I1a では band の軸と θ とファセットのプロットが全体表示から動かなかった。PR #275 のレビュー、オーナーの決定。行 I1b で上のとおりに動かした）。band の軸の層（棒・積んだ棒・誤差棒・規則線）の、帯が 1 画素以上の道は、見える範囲にかかるカテゴリだけを回り、目盛りはビューの範囲に中央が入るカテゴリのうち k の倍数の番号のものに付ける（パンしてもラベルが同じカテゴリに留まる）。polar の半径のパンは、縦の移動で動かし、上へのドラッグでデータが外へ動く（`Pan` は画素の量だけを受け、押した位置を知らないので、放射の向きへの射影は使わない）。矩形ズームは、矩形の中心から最も近い点と最も遠い点の距離を半径の範囲にする。半径を拡大したときの外側の縁の切り抜きは §4.4（以上、行 I1b の実装で決めた。Issue #278）
- **行 I1b の実装で決めたこと**（Issue #278）:
  - `ViewAxes` は、型を足さずに値を足した: `X2`・`Y2`（二次のスケール）と `All`（4 つすべて。行 K1 からは `Z` も含めた 5 つ、§13.8 の「行 K1 の操作」、Issue #509 の決定 14）。各値が 1 つのスケールを表す。パネルの中の組み込みの操作（ドラッグ・ホイール・ピンチ・2 本指スクロール・キーボード）は `All` を渡し、`ViewOperations` の `axes` の既定も `All` にした。二次のスケールのない `X2`・`Y2` は、変換の軸（主に従う）の操作として主を動かす。各スケールの画素の割合は、そのスケールの `Reverse` を当てて求める（行 I1a は `Reverse` を見ていなかったので、反転した軸でズームの中心とパンの向きが逆になっていた。同じ書き換えで直した）
  - 制約（`IViewConstraint`）が読んで直すのは主の x と y で、主と一緒に動いた二次のスケールは、制約が主に加えた変化を同じ割合で受ける。`SetView` も二次のスケールを主の変化と同じ割合で動かす。ズームの限界は 4 つの軸すべてに当てる
  - 通知は、ビューが変わったパネルごとに 1 回出す（ファセットで共有する軸を動かせば、それを共有するパネルの数だけ）
  - `AutoRangeY` は、ファセットのないプロットだけに当てる。ファセットのパネルの行は列の一部で、ピラミッドはその範囲に答えないので、y を残す
  - 図では、`Back`・`Forward`・`CanGoBack`・`CanGoForward` とキーボードの操作は、最後に操作したパネル（押した・ホイールを回した・ジェスチャの場所のプロットとパネル、またはビューの操作の API の相手）に向ける。`ResetAll` はすべてのプロットのすべてのパネルを全体表示にする。`SetFigure` は、プロットの数が前と同じなら各プロットのビューを残し、写像が変わったプロットだけが全体表示に戻る（`SetPlot` と同じ規則）。プロットの数が変わったとき、または 1 つのプロットと図を入れ替えたときは、前のドラッグ・選択・注釈のずれを捨て、次のフレームを描くまで、エンジンが最初のフレームを描く前と同じに扱う。領域のヒットは何も返さず、パネルの要る操作は `InvalidOperationException` を投げる（Issue #880）
  - 履歴の 1 項目はプロットの全パネルの 4 つの軸を持ち、項目の場所は最初に積むときに深さの分だけ 1 度に取る（行 I1a の確保の規則と同じ）

### 6.3 ヒットテスト

- **場所の当たり判定（行 I1a）**: `PlotEngine.HitArea(Vector2 pixel)` は、画素の位置にあるものを `HitArea`（構造体）で返す。種類（`None`・`Panel`・`AxisX`・`AxisY`・`AxisX2`・`AxisY2`・`Legend`・`Title`・`Figure`。`Figure` は図の余白とセルの間。行 I4a が `Annotation` を、行 K1 が `Panel3D` と `AxisZ` を足す。下の注釈の項と「3D の場所」）と、`PanelId`。軸の場所は、軸の帯（目盛り・ラベル・軸のタイトルの矩形、§4.6 の配置の結果）である。配置の結果だけを読むので、データの量によらず、パネルの数に比例する。行 I1b では、図はセル（プロットの領域）で、プロットはパネルの矩形で分け、パネルの外の画素は、その行か列で最も近いパネルの、その辺に描く軸（ファセットで外側だけに描く共有の軸を含む、行 G6b）の帯とする。辺とパネルの間の帯（ファセットの見出し）は軸に含めない。割り当ての表（§6.5）はこの種類で入力を分け、アプリは右クリックのメニューなどに使う。点や系列の最近傍（下の表）は行 I2a である（Issue #337）
  - **注釈（行 I4a、Issue #382 の決定 9）**: `HitAreaKind.Annotation` を足し、`HitArea` に注釈の番号 `Annotation`（`int`、注釈でなければ −1）を足す（行 I4a の実装、Issue #386 の決定 1: 位置の引数は `HitArea(HitAreaKind Kind, PanelId Panel)` のままで、番号を受けるコンストラクタ `HitArea(HitAreaKind kind, PanelId panel, int annotation)` を足す。番号は 1 ずらして持ち、`default(HitArea)` の `Annotation` も −1 になる）。パネルの中で、ドラッグできる注釈（`Draggable` が真）に当たれば、`Kind` を `Panel | Annotation`（両方のフラグ）にし、`Annotation` に番号を入れる。割り当ての表は場所のフラグの集合で合わせる（`InputBinding.Areas`）ので、注釈の上は `Panel` を名指す項目（ホバー、ホイール、選択、パン）にも、`Annotation` を名指す項目にも合う。`Annotation` を名指す項目は注釈の上でだけ合う。`HitAreaKind.All` は `Annotation` を含む（PR #383 のレビュー、Issue #382 の決定 17）。パネルの外の注釈の部分は切り抜かれて描かれないので当たらない

| 対象 | 方法 | 計算量 |
| --- | --- | --- |
| 時系列、X の最近傍 | カーソルの X をスケールの空間へ戻し、X の二分探索（等間隔なら計算） | O(log N) |
| 時系列、XY の最近傍 | 半径内の画素列それぞれで、カーソルの Y を含む min / max のバケットをピラミッドで降りて探す | O(列の数 × 水準 × バケットの幅) |
| 散布（CPU の道の層、行 R3a） | 最後の記録で写した画素の並びを全部調べる（rect と同じ。131,072 点まで）。X のモードは、カーソルからの x の差が半径以内の点を、x の差を距離として比べる。XY のモードは、半径 + 点の半径の中の点を、中心までの距離で比べる（行 R3f の `SizeBy` の層では、点の半径はその点の直径の半分）。どちらのモードも、最も近い距離から 0.5 画素の中の候補では行の小さい方（Issue #523 の決定 2 で、X のモードの「同じなら y の差が小さい点」を消した。行 R3c で、行 R3a の「後の行（上に描かれた点）」から変えた。Issue #471 の決定 8・16。索引の道は決定 21 でこの式を緩め、0.5 画素の中の 1 点を答える。下の「同じ距離」）。答えは点の x と y の値と行。描かなかった点（数の列の色の値が NaN）には答えない: 記録のときに、その点の画素を NaN にしておく（rect の要素ごとの色も同じ。PR #439 のレビュー）。polar のパネルは答えない（ほかの Geom と同じ）。Issue #569 から、中心の画素がパネルの矩形の外にある点には、どちらのモードでも答えない（下の「散布の点が答える範囲」）。索引の道の層は下の 2 行（行 R3c） | O(層の点の数) |
| 散布（索引の道、生の点で描いている層。行 R3c） | 距離は描いた位置（頂点シェーダと同じ量子化で求めた画素）で測り、x と y は倍精度の真の値を返す（下の「散布の索引の道」）。探し方は最良優先の探し（下の「散布の索引の道」の「探し方」、Issue #496）。Issue #569 から、ビューにかからないセルは降りず、描いた位置がパネルの外にある点には答えない（下の「散布の点が答える範囲」）。行 R3d2 から、点ごとの大きさを持つ層では、その点の直径の半分に半径を足した中で答え、エンコードが「描かない」とする点（欠けた色と大きさ）には答えない。前の形は、`SpatialSnapshot.GetCells`（§3.4）でカーソルの半径にかかる葉を引き、葉ごとに先頭の `LeafCapacity` 点までを `ReadPoints` で読んで調べる | O(降りたセルの数 + 読んだ葉の点の数)。待ち行列が一度に持つのは 65,536 セルまでで、あふれたら暫定で答える（決定 20）。葉 1 つで読む点は `LeafCapacity` まで。1e9 点で読んだ点の p99 は、一様で 3,952〜7,628 点、塊の中心で 1 点だった（塊の中心はセル 20 個で答えた。Issue #496。表示の矩形で探しを限った試作の値である。ビューで限らなかった行 R3c の最初の実装は、`X` のモードの 1e-6 の表示で p99 1,178,324 点を読んだ。ビューで限った Issue #569 の後は、同じ場面で p99 3,952 点） |
| 散布（索引の道、密度で描いている層。行 R3c） | カーソルの下の描いたビンの点の数を `SeriesHit.Count` で返す。数の色の密度（行 R3d2）では、ビンの値の平均を `MeanValue` で返す。点そのものは返さない。ビンは描画と同じ規則（行 R3b1 の水準、祖先のタイル、葉の塗り。§5.5.2）で引く。タイルは `DensityTiles.TryGetTile`（§3.4）が目次の二分探索で引く | O(log タイルの数) |
| 棒・エラーバー（数の x） | X の最近傍は系列と同じ二分探索。XY は半径の窓の行の矩形、多ければピラミッドの極値で最も伸びた棒（行 I2c） | O(log N) |
| 棒・エラーバー（カテゴリの x） | カーソルの下のカテゴリ、なければ最も近いカテゴリの極値の行（行 I2c） | O(1) |
| 矩形 | 最後の記録で写した画素の矩形を全部調べる（131,072 要素まで、行 I2c） | O(要素の数) |
| 数の色のエラーバー（行 R3e4） | 最後の記録で写した x・YMin・YMax の画素を読む。数の x は半径の画素列の範囲を二分探索で引き、カテゴリの x は全部を調べる（131,072 要素まで、Issue #810 の決定 1） | O(log N + 範囲の要素の数)、カテゴリの x は O(要素の数) |
| 3D の point と line（小さい道、行 K1） | フレームが `Vector3` を作る走査で、同じ行の画素の位置も倍精度の行列で求めて層ごとに持ち（1 層 8 B × 131,072 = 1 MB）、`HitTest` はその並び（点と線の頂点）を全部調べる（131,072 行まで。Issue #509 の決定 25）。`X` も `XY` と同じく半径の中で画面の距離が最も近い点。同じ距離の式は散布の CPU の道と同じ。答えは x・y・z の値と行（§13.8 の「行 K1 のヒットテスト」） | O(層の行の数) |
| 注釈（行 I4a） | ドラッグできる注釈を並びの後ろから、最後の記録で写した画素の形で調べる。線は線分への距離、矩形は内側と縁、テキストは文字の箱、マーカーは大きさ。半径は 4 DIP | O(注釈の数)（1,024 個まで） |

- ヒットテストの契約は「画面の位置・半径（画素）・パネルのビュー」を受け取る。2D の層は画面の位置をスケールの空間へ戻し、3D の層（§13.8）はカメラからのレイにする。契約に 2D の座標を前提にした型を出さない。行 K1 の 131,072 行以下の 3D の層は、レイでなく、フレームの中で CPU が求めて持った画素の並びを全部調べて答える（§13.8 の「行 K1 のヒットテスト」）
- **3D の場所（行 K1）**: 3D のパネルの場所は `Panel | Panel3D`、z の軸の帯は `AxisZ` である（`HitAreaKind` に `Panel3D` と `AxisZ` を足す。§13.8 の「行 K1 の操作」）
- ヒットテストは UI のスレッドで行い、要件 P-5（1e9 点で p99 1 ms 以下）を満たす
- **系列の最近傍（行 I2a、Issue #337）**:
  - **API**（決定 2）: `int PlotEngine.HitTest(Vector2 pixel, float radius, HitMode mode, Span<SeriesHit> results)`。呼び手のバッファに書き、確保しない（不変条件 3。ホバーは毎フレーム呼ぶ）。描く前は `InvalidOperationException`（ビューの操作の API と同じ）
  - **`SeriesHit`**（構造体）: プロット、パネル、層、系列、行の位置、x と y（その層のデータの単位）、画素の距離、行が派生の表のものか、暫定か。x と y の欄は不変条件 12 の例外で、3D では z の欄を足す（決定 11）。行 K1 が `Z`（`double`、その層の z のデータの単位。2D の層のヒットでは NaN）を足す（Issue #509 の決定 8）。形は init のプロパティ `public double Z { get; init; } = double.NaN;` で、今の位置の引数（コンストラクタ）を変えない（Issue #509 の決定 30）。初期化子はコンストラクタを通る値にだけ当たるので、`default(SeriesHit)` の `Z` は NaN でなく 0 である。エンジンが作るヒットはコンストラクタを通るので、2D の層のヒットは NaN になる。XML ドキュメントに「`default` では 0」と書く（PR #520 のレビュー）
    - 行 R3c は、ヒットが表す点の数 `Count`（`long`）を足す（Issue #471 の決定 2）。行を 1 つ指すヒット（散布の点と、ほかのすべての層。Issue #471 の「設計を書きながら決めた細部」）は 1、散布の密度の領域のヒットは、カーソルの下の描いたビンの、正規化する前の点の数（§5.5.2 の「広さで正規化する」の前の数）である。点の数は座標でないので、不変条件 12 の例外を増やさない
  - **`HitMode`**（決定 6）: `X` は、系列ごとに、カーソルの x に最も近い行を返す。半径は使わない（ホバーで各系列のその x の値を読むため）。`XY` は、半径（画素）の中で最も近い点を返し、なければその系列は答えない。最も近さは半画素の内で決める: 見つけた最も近いものより半画素以上近づけない範囲は降りない（Issue #341 の決定 5。密な系列は 1 画素列の中でカーソルの y を何度も横切り、そのうち最も近いものをきっちり探すと全部を読む。1e9 点で 66 ms かかった。ホバーには見分けられない差である）
  - **パネル**（決定 7）: カーソルの下のパネル（`HitArea` が `Panel` の所）だけで答える。パネルの外は 0 件。図では、カーソルの下のセルのプロット。polar のパネルは、画素が軸に沿わないので答えない（0 件。Issue #341 の決定 1）
  - **答える層**（決定 4）:
    - 系列の層（line・step・area・band）は、上の表の「X の最近傍」と「XY の最近傍」
      - **カテゴリの x の line・step**（行 R3e1、Issue #800 の決定 3）: 数の x の line と同じく、描いた点のうちカーソルに最も近い点の行を返す。描いた点は、カテゴリごとの最初・最後・最小・最大の行（§5.5.3 の「カテゴリの x の line と step」）で、カテゴリの数が画素より多いときは、画素列ごとにまとめた 4 点である。まとめた 4 点は、それぞれ自分の行を持つ（列の最初のセルの最初の行、最後のセルの最後の行、最小と最大の y の行）。ヒットテストは、決定 3 のとおり、カーソルに最も近い描いた点のその行を返す。`X` は x の差が最も近い点で、x の差が同じ点（1 つのカテゴリか 1 つの画素列の点）の中では y の差が最も近い点、`XY` は半径の中で画素の距離が最も近い点を返す。点の x は描いた位置（band の真ん中か画素列の中央）で測る。NaN で描かなかった点と、step の曲がり角は答えない。`SeriesHit` の x は番号、y はその行の値で、色で分けた系列の行は `SplitPlan` が元の表の行に戻す。flip は x を画面の縦で読み、polar は答えない（ほかの系列と同じ）
    - **要素の層（行 I2c、Issue #355）**: 棒には普通・カテゴリ・積み上げ・浮いた棒・並べた棒がある（Issue #341 の決定 2）。I2a の設計の出発点の文（`X` は x の幅にカーソルの x が入る要素）は、棒の間の隙間でホバーが消えるので、次の形にした
      - **数の x の棒**（決定 1・2）: `X` は、系列と同じく、x が最も近い行を距離によらず返す（x の二分探索と、y の NaN を飛ばすピラミッドの探索。4W を超えて画素列ごとにまとめて描くときも同じ）。y は棒の値。`XY` は、カーソルから棒の矩形（x ± 幅 / 2、根元から値まで）への画面の上の距離で、半径の中で最も近い棒を返す。半径の窓の行が、総当たりで読む行の上限（64 行）より多いときは、ピラミッドの極値で窓の中の最も伸びた棒を選ぶ（カーソルが根元より上なら最大、下なら最小）。最も近さは系列と同じく半画素の内で決める
      - **カテゴリの棒**（決定 3）: カテゴリの全部の行の極値を描くので、ワーカーのカテゴリの最小と最大の仕事（`CategoryExtremes`）に、極値の行も持たせる。カーソルが根元より上なら最大の行と値、下なら最小の行と値を返す。`X` はカーソルの下のカテゴリ、なければ最も近いカテゴリ。`XY` は、そのカテゴリの描いた矩形への距離
        - band の幅が 1 画素未満のとき（§5.5 の「画素より多いカテゴリ」。画素列ごとにカテゴリをまとめ、区間の極値を描く）は、カーソルの下のカテゴリが 1 つに決まらない。数の x の棒の決定 2 と同じく、カーソルの画素列の区間のうち、根元より上なら最大を持つカテゴリ、下なら最小を持つカテゴリの、その極値の行と値を返す（区間の極値はカテゴリの最小と最大のピラミッドから引く。Issue #355 の決定 10、PR #356 のレビュー）。`XY` は、半径の画素列の区間ごとに同じ極値を引き、描いた矩形への距離で最も近いものを返す
      - **積み上げの棒**（決定 4）: 数の x は、積み上げの表（各群の x の和集合）の行と、群の外側の端（累積）を返す。カテゴリの x は、セル（群 × カテゴリ）を行の位置にする（行は `群 · カテゴリの数 + カテゴリ`）。どちらも派生の印を立て、系列の番号は群ごとに 2 つずつ: 正の側の棒が 2 · 群、負の側の棒が 2 · 群 + 1 である（行 I2c の実装、PR #360 のレビュー。数の x の積み上げも、群の正と負の部分が同じ番号を取っていた）。fill の位置は、割った後の値を返す
      - **高さのない棒**: 根元と値が同じ棒（積み上げの、値が 0 の側を含む）は描かないので、答えない（PR #360 のレビュー）。`X` で最も近い行が高さのない棒なら、その系列は答えない
      - **半径の端**: `XY` の「半径の中」は、系列・棒・矩形とも、半径より近いものである（半径ちょうどは答えない。PR #360 のレビュー）
      - **並べた棒（dodge）**（決定 5）: `SeriesHit.X` は行のデータの x のままにする。ホバーの印の画素だけに、並べたずれ（その部分の枠の中心）を足す。分けた部分の行は、`SplitPlan` が元の表の行に戻す（I2a と同じ）
      - **エラーバー**（決定 6）: band と同じく、1 つの行で系列を 2 つ返す（下の端 0、上の端 1）。`X` は x が最も近い行。`XY` は、縦の線分とカップ（幅は DIP）への画面の距離。半径の窓の行が総当たりの上限より多いとき（4W を超えると画素列ごとにまとめて描き、カップを描かない）は、決定 2 と同じく極値で選ぶ: カーソルが窓の YMax の最大より上ならその行、YMin の最小より下ならその行、その間ならカーソルの y を含む線分があるので、その行（PR #356 のレビュー）。行 I2c の実装（Issue #359）は、含む行を、YMin の最小と YMax の最大で区間を半分ずつ降りて探す（どちらかで退けられない区間だけを降り、64 行以下は 1 行ずつ読む）。横の距離が最も近い行を選ぶと、その行の線分がカーソルの y を通らず、距離が 1 画素を超えて外れた。カテゴリの x のエラーバーは、カテゴリの棒と同じく極値の行を持たせる（YMin の最小の行、YMax の最大の行）。数の色のエラーバー（行 R3e4）は、色の値が NaN の要素を描かないので、その要素に答えない（Issue #504 の決定 8）。探し方は、矩形と CPU の道の point と同じく、記録の段で写した見える要素の x・YMin・YMax の画素を層に持って読む（Issue #810 の決定 1）。描かない要素（色か端が NaN）は画素を NaN にして答えない。`XY` は、数の x では x の画素が単調なので、半径の画素列の範囲を二分探索で引き、その範囲を全部読む。カテゴリの x では行の順に並ぶので全部読む。距離は縦の線分と端の線（4W を超えても描くので常に含める）への画面の距離である。`X` は、描いた要素のうち x が最も近いものに答える。x の差が同じなら、上に描いたもの（後の行）に答える（矩形と同じ、Issue #810 の決定 10）。数の色では画面の外の行に答えず、定数の色の `X` が画面の外の行にも答えるのと違う（パネルの中だけに答える point の層と同じ、Issue #569）。数の色の `X` は記録の段で写した見える要素だけを読むので、画面の外の行を持たない。これは、描かない行に答えない契約から来る。今の道（1 つの画素列に 65 行以上あると、ピラミッドの極値で 1 行を選ぶ）は色の列を見ないので、描かない行に答えることがあり、数の色では使わない。数の色の bar が描かない棒に答える件は、同じ根の別の Issue（Issue #811）で、行 R3e4 の実装の PR が直す（Issue #810 の決定 13）
      - **矩形**（決定 7）: 索引がなく並びも決まらない（131,072 要素まで）ので、最後の記録で写した画素の矩形を全部調べる。`X` は、x の幅にカーソルの x が入る矩形のうち、y の範囲にもカーソルが入るもの、なければ y が最も近いもの。`XY` は、半径だけ広げた矩形にカーソルが入るもののうち、最も近いもの。同じ距離なら、上に描いたもの（後の行）。x と y は矩形の中心
      - **x と y と印**: 棒は x と値（積み上げは外側の端）、エラーバーは x と各端、矩形は中心。ホバーの印の色は、棒と矩形は塗りの不透明の色、エラーバーは線の色（I2b の `HitColor`）
      - flip は x を画面の縦で読み（系列と同じ）、polar は答えない（0 件）
    - 数の x の積み上げ（area・bar の stack と fill）の系列は、積み上げの表（各群の x の和集合）の行を返し、派生の印を立てる（その行は元の表の行でない。Issue #341 の決定 3）
    - **`Group` で分けた line と step**（行 R3g）: 分けた層と同じく、系列ごとに答え、行は元の表の行である。系列の番号はグループの番号で、`ColorBy` と一緒なら、色のカテゴリの番号 × グループの数 + グループの番号である。`XY` は、半径の中の x の行の範囲を 2 回の探索で求め、64 行以下ならまとめて調べる（画素列ごとに探索しない。どの系列の層も同じ）。`HitTest` は、どちらのモードでも系列ごとに答える。いちばん近い 1 本だけに答えるのは、ホバーの既定（§6.5）だけである
    - 積み上げの系列の番号は、群ごとに 2 つずつ取る。正の側が 2 · 群、負の側が 2 · 群 + 1 で、積み上げの棒と同じである。area の各側（0 の隣の群は area、外の群は band）は、外側の縁（累積、描いた線の値）の 1 本だけで答え、band の内側の縁は答えない。内側の縁は、0 の側の隣の群の外側の縁と同じ値で、その群が答える。見つけた行で側の高さがない（内側の縁と外側の縁が等しい。0 の隣の群では外側の縁が 0）なら、棒と同じく、その側は答えない（`X` も `XY` も、見つけた行で判断する。`XY` で最も近い行の側に高さがなければ、半径の中のほかの行は探さず、その側は答えない。PR #666 のレビュー）。範囲の統計（§6.5 の「計測」）も同じ番号で、各側の外側の縁の値を出す。Stat の層を積んだもの（色で分けたヒストグラムなど）と fill も同じである（Issue #361 のオーナーの決定、2026-11-28）
      - **今までの形**: 一番下の群（area の 1 系列）は 2 · 群、上の群（band の下と上の縁）は 2 · 群と 2 · 群 + 1 だった（PR #352 のレビュー。群ごとの系列の数で番号を取ると、band の上の縁と次の群の area が同じ番号になった）。正と負の両方を持つ群では、正の側と負の側の部分が同じ番号を取り、1 つの層に同じ系列のヒットが 2 つ出た。点の選択（§6.4）は (層, 系列, 行) で重なりを除くので、高さのない正の側が先に入ると、負の側の点が選択から落ちた（Issue #361）。片方の符号だけの積み上げでも番号が変わる: 正だけなら、上の群の外側の縁が 2 · 群 + 1 から 2 · 群 になり、内側の縁（2 · 群）は答えなくなる。負だけなら、外側の縁が 2 · 群 から 2 · 群 + 1 になる。群は今までどおり系列 / 2 である
    - image は、どちらのモードでも、カーソルの下のテクセル（段 0）を返す。x と y はテクセルの中心（データの単位）、行の位置はラスタの列でのそのテクセルの要素の番号（RGBA では最初のチャネルの番号）。値は、呼び手がその番号で列から読む（PR #338 のレビュー）
    - rule・segment・text・custom は答えない。必要になったら行を立てる
    - **行 R3e3 の大きなデータの道の層**（要素が 131,072 を超える segment・rect・数の色の bar と、数の色の rule・errorbar、§5.5.3、Issue #504 の決定 21〜24）: 要素で描いたフレームでは、描いた要素を上の要素の層と同じ決まりで総当たりする（描く要素は 131,072 以下）。行 R3e5 から、時間で密度に替わった 131,072 以下の層も、下の密度の決まりで答える。密度で描いたフレームでは、カーソルの下の画素のビンを返す: `Row` は −1、x と y は画素の中心（カテゴリの x では番号）、距離は 0、`Count` は 0、`MeanValue` は色の値の平均（1 色の層では null）。何も描いていない画素は答えない。ツールチップは、点の数の代わりに「mean = 平均」を書く。ビンのクリックは、画素の範囲を矩形として選ぶ（§6.4）。画面が動いている間は、動かした絵の画素を暫定の印つきで答える
    - **散布の点が答える範囲（行 R3c、Issue #569 の 2026-11-21 の決定）**: point の層は、CPU の道も索引の道も、パネルの中に描いた点だけに答える。行 R3c の最初の実装（Issue #523）は、どちらの道も、パネルの外の点に答えた（下の「今までの形」）
      - **パネルの中に描いた点**: 点の中心の描いた位置が、パネルの矩形の中（辺の上を含む）にある点である。描いた位置は、CPU の道では記録で写した画素、索引の道では下の「描いた位置で測る」の画素である。印がパネルにかかっていても、中心がパネルの外にある点には答えない
      - **辺の許容**（Issue #569 の 2026-11-22 の決定）: 判定は、両方の道で、パネルの矩形を各辺 0.01 画素広げて行う（`HitScan.EdgeSlack`）。索引の道は頂点シェーダと同じく `float` で点を置くので、値がビューの端ちょうどの点が、辺から `float` の 1 刻み（測ると 2 × 10^-5〜2 × 10^-4 画素）だけ外に描かれる。許容がないと、その点に索引の道だけが答えず、辺の上の点に答えることと、両方の道で同じ答えになることが崩れる。0.01 画素は、測った刻みの 50 倍以上あり、描いた画では見分けられない
      - 値を定義域に留める軸（`Clamp`）では、ビューの外の値の点を、ビューの端に描く（§5.5.2 の「常駐のセルとページ」）。その点は、描いた位置がパネルの辺の上にあるので、答える
      - `X` と `XY` の両方のモードに当てる。今までの `XY` は、カーソルがパネルの辺から半径の中にあるとき、辺の外に中心のある点にも答えた
      - **索引の道の探し**: `SpatialSnapshot.Nearest` は、描画の `Record` と同じ判定で、ビューにかからないセルを降りない（x か y で、セルの箱がビューの範囲と重ならないセル。`Clamp` の軸は、どのセルもかかるものとして扱う）。読んだ点のうち、描いた位置がパネルの外にある点は、候補にしない。試作（Issue #496、`spike/r3c-nearest`）の探しは、表示の矩形を受け取り、矩形の外の点を調べなかった。製品の探しには、その制限がなかった
      - **CPU の道**: `HitScan.Points` は、記録で写した画素がパネルの矩形の外にある点を、候補にしない（描かなかった点の画素を NaN にしてあるのと同じ扱いで、点ごとに比べが 4 つ増える）
      - **読む点の数（`X` のモード）**: 読むのは、カーソルの x から半径の中の縦の帯にかかり、かつビューにかかる葉の点である。探しは、x の差が 0.5 画素以内の点が見つかるまで、帯の葉を読み続ける（下の「探し方」と「同じ距離」）。今までの形は、帯の葉を y の範囲の全体にわたって読んだので、点が疎な拡大では、画面の外の葉まで読んだ。行 R3c の計測（PR #574 の記録 `docs/benchmarks/r3c-hittest.md`。NativeAOT、1e9 点、1,920 × 1,080、半径 8 画素、ほかのプロセスは 2.4〜7.5 コア）では、一様な分布の 1e-6 の表示で、読んだ点が p99 1,178,324・最大 1,885,338、時間が p99 27.2〜28.2 ms で、要件 P-5 の 1 ms を超えた。0.01 % の表示も p99 5.1〜5.7 ms だった
        - ビューで限ると、読む点は、画面の中の帯の葉の点までになる。試作（表示の矩形で限った形、1e9 点、`X` のモード）は、p99 57 µs 以下で、読んだ点は p99 7,628 点までだった（Issue #496 と Issue #526 の 2026-11-14 のコメント）
        - 読む点に上限は置かない（答えの正しさを保つため。Issue #569 の、PR #581 のレビューについての 2026-11-21 の決定）。帯の中で x の差が 0.5 画素以内の点が見つからない画面では、帯の葉でビューにかかるものを全部読む。その数は、一様な点なら、層が画面に描く点の数 ×（2 × 半径 + 1）÷ パネルの幅ほどである
        - **限界（縦線のデータ）**: カーソルの列の中でビューにかかる葉の点の数には、上限がない。そのため、同じ x に多くの点が並ぶデータ（縦線）では、要件 P-5（p99 1 ms）が成り立たないことがある。パネルの中に絞っても、線の点はビューの中にあるので、読む点は減らない。カーソルが線から 0.5 画素より離れて半径の中にあると、線の点の x の差はどれも 0.5 画素より大きく、箱がカーソルの x にかかる線の葉を全部読む。読む点は、線にかかってビューにかかる葉の点の数まで増え、葉が隣の線の点も持てば、それも読む（対角が 0.5 画素以下のセルは、先頭の 1 点で代表する）。カーソルが線から 0.5 画素以内にあれば、線の点で答えが決まり、残りの葉は降りない。縦線の場面は §9 で測って値を記録し、P-5 に収まらない値が大きければ、そのとき上限の要否をオーナーが決める。Issue #569 を閉じる PR の計測では、1e9 点の縦線（1e6 本に 1,000 点ずつ、1e3 本に 1e6 点ずつ）で、カーソルが線から 1 画素以上離れると、y の全体の表示で 1,023 セル・195 万〜200 万点を読み、p99 36.6〜56.2 ms だった（§9 の「散布のヒットテストと選択」の測り直しの結果）。オーナーは、読む点に上限を置かず、限界として記録すると決めた（2026-11-22、Issue #569 の Decision）
      - **利用者から見て変わること**: 答えが変わるのは、カーソルの半径の中に、中心がパネルの外にある点があるときだけである。パネルの中に描いた点だけの画面では、答えは今までと同じである
        - `HitMode.X`（ホバーの既定）: 拡大した表示で、カーソルの x の上か下にあっても、見えている y の範囲の外の点には答えなくなる。y を拡大して点が画面から出ると、その x のホバーは消える。たとえば、縦線のデータ（同じ x に多くの点が並ぶ）を y で拡大して、線の一部だけが見えている画面では、今までと違う点（見えている部分の点）に答える。線がビューの y の範囲から全部出ていれば、何にも答えない。同じ x の近くに点が密に集まった列をビューが上下で切っている画面でも、答えは見えている部分の点になる
        - `HitMode.XY`: カーソルがパネルの辺から半径の中にあるとき、辺の外に中心のある点には答えなくなる。たとえば、パネルの右の辺を中心がわずかに越え、印の左の半分だけが見えている点には、カーソルを重ねても答えない
        - 系列（line・step・area・band）と棒の `X` は変えない（カーソルの x に最も近い行を、距離によらず返す。上の「`HitMode`」）
      - **今までの形**（Issue #523 の実装）: 索引の道の `Nearest` は、セルを、カーソルからセルの箱までの距離の順に取り、ビューを見なかった。`X` のモードの距離は x の差だけなので、カーソルの x を含むセルは、y の範囲の全体にわたって距離 0 になる。CPU の道の `HitScan.Points` は、最後の記録で写した全部の点の画素を調べ、パネルの矩形を見なかった。どちらのモードでも、パネルの外の点が半径の中にあれば答えた
      - **間引いている `Points` の層**（Issue #567 の 2026-11-21 の 2 つ目の決定。実装は行 R3b2 の実装の 6 本目の PR）: 予算を超えて、ブロックの先頭だけを描く層（§5.5.2 の「`Points` と予算」）は、描く点だけに答える。ブロックの先頭に入らない点には答えない。実装（Issue #674）: 探し（`SpatialSnapshot.Nearest`）は、層の段を受け取り（`DrawnPoints`）、描かない点を候補にしない。写しの位置 j の点は、そのブロックの点の数を n、段の点の数を ⌊s × n⌋ として、j × 104,729⁻¹ mod n が ⌊s × n⌋ より小さいとき描かれる（GPU の上のブロックの k 番目の点は、写しのブロックの k × 104,729 mod n 番目の点なので。逆数は拡張ユークリッドの互除法で求め、ページの最後の短いブロックのほかは部分で 1 つ）。ブロックの点の数 n は、その部分が記録に使う $B_i$ と同じ値である（§5.5.2 の「ブロック」。行 R3b3 から、同じ層でも部分ごとに違いうる）。点が半画素の中にあるセル（上の「探し方」）は、描く最初の点で答え、描く点がなければ答えない。葉の読む点の上限を超える葉は、読んだ点に描く点がなければ、その後の描く最初の点で答える。答える段は層が求める段で、送り直しの途中（持っている段が短いページ）でも変えない。そのフレームは暫定なので、答えにも暫定の印が立つ（常駐していない点と同じ形）。段が点を描かない（f が 1/512 を下回る）層は、何にも答えない
        - 点を描くのは、その点のブロックの並びでの順番が、求める段の先頭の点の数より小さいときである。ブロックの k 番目の点は、写しのそのブロックの (k × 104,729) mod n 番目の点なので（n はブロックの点の数）、写しのブロックの中の位置 q の点の順番は、104,729 の n を法とする逆数 v を使って、(q × v) mod n で求まる。この逆数は、現れるどの n にもある。n は、満ちたブロックでは 512〜32,768、最後のブロックではその残りの点の数（2 のべきとは限らない）なので、いつも 1〜32,768 である。104,729 は素数で 32,768 より大きいので、1〜32,768 のどの n とも公約数は 1 だけである（gcd(104,729, n) = 1）。n が 2 のべきであることは使わない。逆数は、ブロックの点の数ごとに 1 度求める（1 つのページで、満ちたブロックと最後のブロックの 2 通りまで）
        - 判定には、求める段を使う。送り直しの途中で、持っている段のほうが短いブロックの点は、まだ描いていなくても答える。そのフレームは暫定なので、答えにも暫定の印が付く（下の「常駐していない点」と同じ扱い）
        - 対角が 0.5 画素以下のセルを先頭の 1 点で代表する形（下の「探し方」）は、セルが満ちたブロックを 1 つ以上含むときだけ使う。そのセルの点のうち少なくとも 1 点は描かれ（最も小さい段 1/512 でも、512 点以上のブロックは 1 点を持つ）、代表の点から 0.5 画素以内にある。答える点そのものは描いていないことがあるが、0.5 画素以内に描いた点がある。満ちたブロックを含まないセルは、葉まで降りて、描く点だけを調べる
      - **選択**（§6.4）は変えない。選択の行の集合（`SelectedRowsAsync`）は、述語（矩形、X の範囲、投げ縄）に入る行で、描いたかどうかを見ない。X の範囲は、y がビューの外の行も選ぶ
    - **散布の索引の道（行 R3c、Issue #471）**: 131,072 行を超える point の層（§5.5.2 の索引の道）は、画面に描いているもので答える。部分（カテゴリ × ファセットのパネル）ごとに 1 つの系列として答え、系列の番号は部分の番号である（Issue #471 の「設計を書きながら決めた細部」）
      - **描いた位置で測る**（決定 1）: 常駐の点は、セルの 2^-32 の目盛りに寄って描かれることがある（§5.5.2 の「限界」）。そこで、カーソルからの距離とホバーの印の画素は、頂点シェーダと同じ量子化（セルの表の基準の目盛りと基準の画素と倍率、§5.5.2 の「GPU での写し方と精度」）で求める。`SeriesHit` の x と y は、`ReadPoints` の倍精度の差に索引の原点を足し、その層のデータの単位に戻した真の値である（不変条件 6）
      - **探し方**（決定 1・19・20、Issue #496 の計測）: 最良優先の探しで答える（`SpatialSnapshot.Nearest`）。セルを、カーソルからセルの箱までの画素の距離の順に、最小のヒープで降りる。最も近い候補の距離 d から d + 0.5 画素を超えるセルは降りない（下の「同じ距離」）。対角が 0.5 画素以下のセルは、先頭の 1 点で代表する。葉は先頭の `LeafCapacity` 点まで読み、元の行は勝った候補の分だけ読む。半径の縁でも許容は同じ 0.5 画素である（決定 21 と同じ）: 対角が 0.5 画素以下のセルの代表の点は、半径から 0.5 画素の中にあるとき、答えることも答えないこともある（PR #537 のレビュー）。`XY` は画素の距離、`X` は x の差を距離にする。どちらのモードも、ビューにかからないセルは取らず、描いた位置がパネルの外にある点は候補にしない（上の「散布の点が答える範囲」、Issue #569）。`SizeBy` の層は、最大の印の半径を半径に足して探す。待ち行列（65,536 セル）があふれたら、あふれたセルは読まず、それまでの最良の点を暫定の印つきで返す（決定 20）。フレームの経路で確保しない。待ち行列の 1 項目は、セルの箱までの距離（`double`、8 バイト）と表の行の番号（`int`、4 バイト）の 12 バイトで、65,536 セルで 786,432 バイトになる。葉の点を読む x と y の作業用の領域（`double` × `LeafCapacity` × 2 = 65,536 バイト）と合わせた 851,968 バイトを前もって 1 度作り、どの問い合わせでも使い回す。試作（`SpatialNearestScratch`）と同じく、スナップショットには持たせない。行 R3c の実装（Issue #523）は、プロットの計画（`PlotPlan`）ごとに 1 つ持つ。そのプロットのヒットテストが索引の道の層に初めて届いたときに作り、後のヒットテストに貸す。層の計画ごとに持つと、部分（64 まで）の数だけ要る。図のプロットは、それぞれ自分のものを持つ。1e9 点で、一様は p99 31〜62 µs、塊の中心は p99 5.9 µs（全部の葉を読む形は p99 3.2 秒、葉 54,241〜145,497 個と点 1 億〜3 億を読む）で、全部を読む参照との誤りは 0 件だった（Issue #496）。この値は、表示の矩形の中の点だけを調べた試作のものである。行 R3c の最初の計測では、製品の `X` のモードは画面の外の葉も読み、拡大した表示で要件 P-5 を超えた（§9 の「散布のヒットテストと選択」の結果、Issue #569。直す形は上の「散布の点が答える範囲」）。直した後の 1e9 点の計測では、`X` も `XY` も、縦線の場面のほかは p99 340 µs 以下だった（§9 の測り直しの結果）
      - **同じ距離**（決定 8、PR #498 のレビューで決めた決定 16、PR #510 のレビューで決めた決定 21）: 最も近い候補の距離 d を先に求め、d から d + 0.5 画素までの候補の中から答える。2 つずつ「差が 0.5 画素以内なら同じ」と比べると推移的でなく（3.0・3.4・3.8 画素の 3 つでは、見る順で残るものが変わる）、答えが候補を見る順に依るので、基準を最も近い距離に 1 つに決める。`X` のモードも、x の差を距離として同じ式で決める
        - 索引の道（決定 21）: 答えは、d から 0.5 画素の中にある、同じスナップショットで決まる 1 点である。対角が 0.5 画素以下のセルの代表の点（先頭の 1 点）も答えになる。元の行は勝った候補の分だけ読む。同じスナップショットと同じカーソルには同じ点を返すが、どの点になるかは写しの順で決まり、元の行の小さい方とは限らない。どの候補も、カーソルからの距離は最も近い距離と 0.5 画素も違わない。行の小さい方を守るには、0.5 画素の中の候補の行を全部読むことになる。塊の中心ではその候補が数百万点になりうるので、最良優先の探しの利点が消える（`docs/design-decisions.md`）
        - CPU の道（131,072 行まで）: d から 0.5 画素の中の候補のうち、元の行の小さい方を答える（決定 16）。最後の記録の画素の並びを全部調べるので、行を全部比べられる。層の行が 131,072 の境をまたいで道が替わると、答える点は替わりうる。どちらの道の答えも、カーソルからの距離は最も近い距離から 0.5 画素以内である
      - **密度で描いている層**（決定 2・10）: カーソルの下の、そのフレームで描いたビン（行 R3b1 の水準のタイルのビン、祖先のタイルのビン、葉の塗りのどれか）で答える。`Row` は −1、x と y はビンの中心（データの単位）、`Count` はビンの正規化する前の点の数、`Distance` は 0 である。モード（`X`・`XY`）と半径によらず、カーソルの下のビンだけを見る。点の数が 0 のビン（描画で透明にするビン）と、どのビンにも入らない位置（範囲の外）では、その部分は答えない（`Distance` とここまでの細部は Issue #471 の「設計を書きながら決めた細部」）
      - **切り替えの帯**（決定 11）: 画面内の点の数が切り替えの帯（しきい値の 0.8 倍からしきい値まで、§5.5.2。行 R3b2 から、予測時間と予算の条件の帯も同じ）にあるときは、層の計画が覚えた、最後に描いた描き方（生の点か密度）で答える。ヒットのたびに数え直さない（数え直すと、画面と答えが食い違う）
      - **索引ができる前**（決定 5）: スナップショットが粗い（`Coarse`）間は、`Draw` によらず粗い密度を描くので（§5.5.2 の「索引ができるまで」）、`CoarseDensity` のカーソルの下のビン（水準 8 のセル）の点の数を、密度の層と同じ形で返し、暫定の印を立てる。空のスナップショット（`None`）では答えない（何も描いていない）
      - **作り直しの間**（決定 5）: 列の版が変わって作り直している間は、前の `Full` のスナップショット（描いているもの、§5.5.2 の「索引ができるまでと、失敗」）で答え、暫定の印を立てる
      - **常駐していない点**（決定 14）: 探しは索引の写しを読むので、常駐の予算に入らずまだ描いていないページの点にも答える（セルごとに常駐を確かめる仕事を持たない）。そのフレームが暫定なら（常駐していないページがある、§5.5.2 の「ページ」）、答えにも暫定の印を立てる。常駐すれば描かれる点なので、画がそろうと答えと一致する。予算を超えて間引いている `Points` の層（行 R3b2）では、ブロックの先頭に入らない点は、常駐しても描かれない。その層は、描く点だけに答える（上の「散布の点が答える範囲」の「間引いている `Points` の層」）
      - **点を先に**（決定 15）: 密度のビンのヒット（距離 0）と、別の層の点のヒットが同時に来たら、点のヒットを先に並べる（`Hover` の並びと、`SelectionTool` のクリックが使う一番目）。ビンが一番になるのは、点のヒットがないときだけである。距離だけで比べると、ビンがいつも勝ち、点の層をクリックで選べない。ツールチップは、今の複数の系列の形で両方を並べる（§6.5）
      - 構築に失敗した層は描かないので答えない（§5.5.2、Issue #471 の「設計を書きながら決めた細部」）。polar のパネルは答えない（行 R3e2 の索引の道の polar も答えない、Issue #504 の決定 5）
  - **行の位置**（決定 3）: 分けた系列とファセットの集めた列は、元の表の行に戻す（§3.4 の「元の位置」）。Stat の層は元の行がないので、派生の表の行（ビンなど）を返し、派生の印を立てる
  - **二次のスケール**（決定 8）: `SecondaryX`・`SecondaryY` の層は、その層の組のスケールで画素からスケールの空間へ戻し、x と y をその層のデータの単位で返す。距離は画面の上で測るので、どの層も同じ物差し
  - **索引がまだないとき**（決定 5）: 待たない（不変条件 7）。ピラミッドを作っている途中の系列は、作ってある水準と統計で答え、暫定の印を立てる。X の統計がまだない層は、まだ描いていない（Pending）ので答えない。描いていない層に答えると、画面にない点を指すからである（Issue #341 の決定 4）。散布の索引の道の層は、索引ができる前は粗い密度のビンの点の数を、作り直しの間は前の確定（`Full`）のスナップショットで、暫定の印つきで答える（上の「散布の索引の道」、行 R3c、Issue #471 の決定 5。Issue #401 の決定 5 の「`Full` になるまでは暫定の印だけを返す」を変えた）
  - **バッファが足りないとき**（決定 9）: 層の順、系列の順に入るだけ書き、戻り値は見つけた数の合計。戻り値がバッファの長さより大きければ、呼び手は足りなかったと分かる
- POC の QuadTree（点ごとのノード）は、10 億点ではノードのメモリが元データより大きくなるため使わず、Morton 順の範囲の表（§3.4）に置き換える

### 6.4 選択とリンク

行 I3 は、選択の行 I3a とリンクの行 I3b に分けた（Issue #364 の決定 1。どちらも大きく、計測も別である）。

- 選択は Vega-Lite の selection（param）に当たる。中身はまず「述語」（範囲・多角形・点）として持つ。散布の点の強調（頂点シェーダが述語で判定する生の点と、述語の領域で切り抜いた密度）と point の層の行の集合は行 R3c で作る（下の「散布の選択」。行 R3a・R3b1 の point の層は、どちらの道も選択に入らない）。選択部分の密度は、Issue #401 の決定 1 ではワーカーが作るとしていたが、Issue #471 の決定 7 で、密度タイルを述語の領域で切り抜く形に変えた
- 矩形と投げ縄で選んだ点の位置の集合が API で要るときは、ワーカーがチャンクごとにビット列（1 ビット/点）を作る。10 億点で 125 MB になるので、要求されたときだけ作る（X の範囲は区間で返す。下の「行の集合」）
- **選択（行 I3a、Issue #364）**:
  - **種類**（決定 3）: `SelectionKind` の `Rectangle`（x と y の範囲）、`XRange`（x だけの範囲、ブラシ）、`Lasso`（多角形）、`Points`（クリックで当たった点の集合）。どれもスケールの空間の述語で、選んだパネルについて持つ。polar のパネルは選ばない（ヒットテストと同じく、画素が軸に沿わない）
  - **持ち方**（決定 7）: プロットごとに 1 つ（図ではプロットごと）。新しいドラッグは前の選択を置き換え、Shift とクリックは点を足す
  - **値の型**（決定 14、PR #365 のレビュー）: ビューの `PanelView` と `PanelView2D`（§6.2）と同じく、抽象の `Selection`（公開の型、変わらない値）と、2D の中身の `Selection2D` に分ける。不変条件 12 の例外を増やさず、3D は `Selection3D` を足す
    - `Selection`: `Kind`、`Panel`（`PanelId`）、`Points`（当たった点の `SeriesHit` の並び。`SeriesHit` は不変条件 12 の例外のまま）
    - `Selection2D`: `X` と `Y`（`ViewRange`。矩形と X の範囲の範囲、投げ縄の多角形を囲む範囲。X の範囲の `Y` はパネルの y 全体）、`Polygon`（投げ縄の頂点。`X` と `Y` の範囲の中の割合の組で、時間の軸の原点の精度を落とさない、§3.6）
  - **API**（決定 7、要件 I-9）: `Selection? PlotEngine.Selection(int plot)`、`event Action<int>? SelectionChanged`（プロットの番号）、`void Select(Selection selection)`（コードから選ぶ。ツールと同じ知らせ。検査: 描いたパネル（なければ `ArgumentOutOfRangeException`）で polar でないこと、種類と中身の組（矩形は `X` と `Y`、X の範囲は `X`、投げ縄は 3 から 1,024 の頂点、点は 1 つ以上）、範囲と割合が有限で、範囲の幅も有限であること（§4.8 の「範囲の幅」）。合わなければ `ArgumentException`）、`void ClearSelection()`（どのプロットの選択も消す。消したプロットごとに知らせる）
  - **ビューの変化**（決定 8）: 選択はスケールの空間なので、ズームとパンでは残す。仕様の写像が変わったとき（§6.2 でビューが落ちるとき）だけ消して知らせる
    - 行 I3a の実装（Issue #368）: 消す条件は、ビューを落とす条件と同じ（計画のスケールの段が変わったか、パネルの数が変わった）で、ビューがあるかどうかによらない。ビューを一度も動かしていないプロットでも、写像が変われば選択は前の空間の述語なので消す
  - **ツール**（決定 6、§6.5）: `SelectionTool`（公開の型、`IPlotTool`）は、`Kind` の形でドラッグを選択にする。ドラッグの間は枠（投げ縄は線）を `Overlay` で描く。`Points` の形は、クリックの位置で `HitTest`（`XY`、半径はホバーと同じ 8 DIP）を呼び、当たった点を足す
  - **投げ縄**（決定 11）: 前の頂点から 1 DIP 以上離れたドラッグの点を頂点にし、1,024 点を超えたら 1 つおきに間引く。点が多角形の内か外かは偶奇の規則で決める
  - **行の集合**（決定 4・9・10）: `ValueTask<RowSelection> PlotEngine.SelectedRowsAsync(int plot, int layer)`。`RowSelection`（公開の型）は `Count`、`Contains(long row)`、区間の列挙を持ち、中身は種類で分ける
    - X の範囲で、x が並んだ系列の層（line・step・area・band と数の x の棒・エラーバー）は、行の区間をその場で O(log N) で返す（ビット列を作らない）
    - 矩形と投げ縄は、ワーカーがチャンクごとにビット列を作る。呼んだスレッドで待たず、終わったら `ValueTask` が終わる（ワーカーのスレッドで終わりうる）
    - 呼び出しはエンジンを作ったスレッドから（§6.1）。`RowSelection` は変わらない値なので、結果はどのスレッドで読んでもよい
    - `Points` は、当たった点の行の並び
    - 答える層はヒットテストと同じ（系列・要素・image）。系列は (x, y) が述語の中の行、棒は x が範囲の中で値（根元から値まで）が範囲にかかる行、エラーバーは線分がかかる行、矩形は範囲と重なる行、image は中心が述語の中のテクセルの要素の番号
    - 分けた層とファセットは元の表の行に戻し、Stat と積み上げは派生の表の行を返す（`RowSelection.Derived`）。rule・segment・text・custom は空を返す
    - 行 I3a の実装（Issue #368）の細部:
      - 投げ縄は、点（線・step・area の行）はその点、縦の区間（band・エラーバー・根元からの棒）はその中点、矩形は中心が多角形の内にある行を選ぶ。矩形の選択と X の範囲は、区間や矩形が範囲に重なる行を選ぶ
      - x が並ばない層（矩形、カテゴリの x の層）は、X の範囲でもビット列を作る。カテゴリの x は band の中央の位置で読む
      - カテゴリの x の積み上げは、セル（群 · カテゴリの数 + カテゴリ）の片側の区間が重なれば選ぶ
      - 分けた層、ファセット、数の x の積み上げは、部分の答えを元の行（積み上げは派生の行）に直して合わせ、行の並びで返す
  - **強調**（決定 5）: 選んだ範囲（投げ縄は多角形）を、テーマの `Foreground` の 15 % で、毎フレーム描く層（§5.4）に重ねる。線の層（line・step・area の外形）は、選んだ x の範囲の部分だけを、線の太さの 2 倍で描き直す（その層の M4 の出力を区間で切る。データ層は記録し直さない）。x の範囲は、X の範囲と矩形はその `X`、投げ縄は囲む範囲の `X` である。点の選択は線を太くせず、各点にホバーと同じ印を描く。選択を変えたフレームはマウスだけのフレームと同じく、残した層を写して上に描く。行 I3a の実装（Issue #368）は、各線の層が最後に描いた折れ線（画面の座標）を持ち、強調ではそれを選んだ x の範囲で切り抜いて描き直す。area は外形を描くときだけ持つ。投げ縄の塗りは、画素の行ごとの矩形で、選択か配置が変わったときだけ作り直す
  - **散布の選択（行 R3c、Issue #471）**: point の層は、上の「答える層」に加わる。選択はこのパネルのスケールの空間の幾何的な述語で、リンクも述語を写すだけなので（下の「リンク」）、point の層の答えはどれも述語から求める
    - **行の集合**（決定 4）: CPU の道（131,072 行以下）は、ほかの層と同じワーカーのビット列で、点（`ShapeKind.Point`、`Sorted: false`）として走査する。索引の道は、索引から引く: 述語を囲む矩形で `GetCells`（§3.4）を呼び、述語の境界の格子の目にかからない内側のセルは、写しのそのセルの範囲の点の行をまとめて立てる。境界の目にかかるセルは、`ReadPoints` の倍精度の値で 1 点ずつ述語を確かめる。投げ縄は、セルが多角形の内・外・またぎのどれかで分け、内は行をまとめて立て、外は読まず、またぎは 1 点ずつ確かめる。どちらの道も、述語の中の点は元の表の行に戻す（分けた層とファセットは上の「行の集合」と同じ）。分けた層とファセットの部分の答えは、行を 1 つずつ並べずに、部分のビット列の連続の範囲から元の表の行のビット列（表の行の数 / 8 バイト）へ、チャンクのキーを 1 度ずつ読んで直接立てる。選んだ行を並べる形は、1e8 点を 8 つに分けた層を広く選ぶと GB の単位になる（PR #549 のレビュー）。行の集合はワーカーで作り、呼んだスレッドで待たない（決定 13）
    - **索引ができる前の行の集合**（決定 13）: 索引の道の層の `SelectedRowsAsync` は、索引が `Full` になるまで待ってから、正確な行の集合を返す（`ValueTask` は、索引ができて行の集合を作り終えたときに、ワーカーのスレッドで終わりうる）。列の版が変わって作り直している途中なら、待たずに前の `Full` のスナップショットで答える。待つのは `ValueTask` で、UI のスレッドは待たない（不変条件 7）。待たずに列を全部走査して返す形（1e9 点で 8 GB を読む）、例外にする形（呼び手が索引の状態を知らないと使えない）は取らない
    - **見た目**（決定 12）: 選んだ点はそのまま描き、選ばない点の不透明度を下げる（層の `Opacity` に 0.2 を掛ける）。選んだ点を強調の色で描く形は、`ColorBy` の色の意味を消すので取らない。点に縁を付ける形は、1e7 点では縁が重なって見分けられないので取らない。範囲の塗り（`Foreground` の 15 %、投げ縄は多角形）は、上の「強調」と同じく毎フレーム描く層に重ねる。CPU の道の point の層も、同じ形で強調する（Issue #471 の「設計を書きながら決めた細部」）。Shift とクリックの点の選択（`Points`）は、ほかの点を薄くせず、重ねの層の印（行 I3a）だけで示す。点の選択は述語でなく行の並びで、索引の道のシェーダは点ごとに行を判定できないためである（Issue #525 の決定 7）
    - **生の点の強調**（決定 6）: 強調はデータの層（残す層、§5.4）に描く。選択が変わったフレームだけデータの層を描き直し、マウスだけのフレームは残した層を写す（要件 P-6）。§5.4 の「残し方と見分け方」の比べに選択の版を足すのはこのためで、上の「強調」の「選択を変えたフレームは残した層を写して上に描く」は、point の層を持つプロットには当てはまらない。述語は、頂点シェーダが点の中心で判定し、外の点の不透明度を下げる。定数のバッファは、run の記録の領域の番号（`Highlight`、強調のない run は 0）だけを持ち、領域の箱と投げ縄のマスク（パネルの大きさ）は、描画のリストの全部の領域をまとめた構造化バッファで渡す。判定した割合（1 か 0.2）は、深度の値に載せてピクセルシェーダへ渡し、色に掛ける。印を途中で切らないよう、はさみ切り（scissor）にはしない。毎フレーム描く層に重ねる形は取らない（選んだ点が多いと、1e7 点で GPU 7〜11 ms かかり、P-6 の 2 ms を超える。§5.5.2 の「試作の計測」）。強調は描いた位置とマスクで、行の集合（上の「行の集合」）は `ReadPoints` の倍精度の値と多角形そのもので判定するので、述語の縁から 1 画素ほどの点では、薄くした点と行の集合が食い違いうる。1 画素の内のずれとして受け入れる（PR #498 のレビュー）
      - **強調のない run の描き方**（行 R3c2、Issue #617 の 2026-11-27 の決定）: 常駐の印のピクセルシェーダは 2 つある。強調のない run（`Highlight` が 0）は、深度を読まないシェーダで描き、強調のある run は、深度に載せた割合を掛けるシェーダで描く。run ごとに選び、続く run が同じシェーダならそのまま描く。1 つのパネルの run は同じ `Highlight` を持つので（強調はパネルごとで、層ごとではないことが前提。層ごとの強調を入れるなら、この形を見直す）、切り替えはパネルごとに多くて 1 回である。深度の読みは、選択のない描画でも、1e7 点・1 部分・6 DIP の全体表示で GPU 時間を 0.89〜0.99 ms 長くしていた（Issue #592 の Result、`docs/benchmarks/r3b2-overlap-budget.md`）。頂点シェーダの判定（`Holds`）の差は測れる大きさではない（判定を残して深度を読まない版は 11.07 ms、両方を外した版は 10.90 ms で、4 回ずつの幅の中）ので、1 つのまま残す。実装（Issue #617）で、Issue #592 の場面と、8・64・6 つの形の部分の場面、同じ全体表示の矩形と投げ縄の選択のある場面を、直す前と後で交互に NativeAOT で 6 組ずつ測った（ほかのプロセスが 1.81〜14.20 コアを使う機械で。`docs/benchmarks/r3c2-no-depth-read.md`）。選択のない場面は、組ごとの GPU 時間の p50 の差の平均で、1 部分が −0.96 ms（後は 10.76〜11.15 ms で、#592 の読みを外した版と同じ幅）、8 部分が −1.17 ms、64 部分が −0.56 ms、6 つの形が一様で −1.46 ms、中央の塊で −0.80 ms 減り、どの組でも後のほうが短かった。選択のある場面は、矩形が 0.00 ms、投げ縄が +0.02 ms（組ごとに −0.11〜+0.13 ms）で、前と変わらない。
    - **密度の強調**（決定 7）: 密度で描いている層は、密度タイルを選択の述語の領域（矩形と X の範囲は矩形の切り抜き、投げ縄はマスク）で切り抜き、領域の中はそのまま、領域の外は不透明度を生の点と同じく 0.2 倍に下げて描く（決定 12）。生の点と同じく残す層に描く（Issue #471 の「設計を書きながら決めた細部」）。選んだ部分の密度は、密度を領域で切り抜いたものと同じなので、ワーカーの仕事はない（Issue #401 の決定 1 の、ワーカーが選択部分の密度を作る形を変えた。1e9 点の大きな選択では、作るのに秒の単位かかる）。投げ縄の縁のビンは、画素の単位で切れる。葉の塗りで描くセル（密度タイルのないセル）は CPU で切る。矩形と X の範囲は、塗りの矩形を 5 つまでに分ける。投げ縄は、マスクの語を読み、画素の行ごとに、中か外かが同じ画素の連続を 1 つの矩形にする（Issue #576。Issue #526 の 2026-11-21 の Decision）。画素の中か外かは、生の点と同じく画素の中心で決める。読む量はパネルの行の数とマスクの語の数で決まり、セルが画面の上で占める画素の数にはよらない。投げ縄では、セルのうちパネルの外の部分は記録しない（層はパネルの切り抜きの中に描くので、描く画素は同じである）。これは、マスクの箱が層の切り抜きと同じ矩形であることを前提にする。切り抜きがマスクの箱の外へ出ていると、`RenderList.DrawRectCutByMask` は例外を投げる（PR #584 のレビュー）
    - **密度のクリック**（決定 9）: `SelectionTool` の `Points` の形のクリックが、密度で描いている層のビン（`Row` が −1 のヒット）に当たったら、そのビンの範囲（スケールの空間）を矩形（`Rectangle`）の選択にする。祖先のタイルで描いたビンや、葉の塗りで描いたセルをクリックしたときは、描いたその大きなビン（セル）の範囲になる（PR #498 のレビュー）。行の集合は上の索引の道で引け、リンクも述語を写すだけで、強調は上の「密度の強調」の切り抜きになる。拡大でビンの大きさが変わるので、同じ画素をクリックしても、選ぶ範囲は拡大の度合いで変わる
- **リンク**（行 I3b、Issue #373）: `LinkGroup` に入れたパネル・プロットの間で、ビュー範囲（x だけ・y だけ・両方）、カーソル、選択を共有する。ファセットの共有する軸は行 I1b のまま一緒に動き、行 I3b は、ファセットのパネルも `LinkGroup` に入れられる形を足すだけで、既定の動きは変えない（Issue #364 の決定 2）。範囲は 1 つのエンジンの中（図のプロットの間とファセットのパネルの間）で、エンジンをまたぐ共有は入れない（Issue #364 の決定 15）
  - **API**（決定 1・8・9）: リンクは操作中の状態で、仕様の写像ではないので、仕様（`FigureSpec`）に書かず `PlotEngine` が持つ（ビューと同じ、§6.2）
    - `LinkKinds`（公開の `[Flags]` 列挙）: `ViewX`・`ViewY`・`View`（= `ViewX | ViewY`）・`Cursor`・`Selection`・`All`。行 K1 が `ViewZ` と `Camera` を足し、`View` を `ViewX | ViewY | ViewZ | Camera` にする（`All` も 2 つを含む。§13.8 の「行 K1 の履歴とリンク」、Issue #509 の決定 15）
    - `LinkGroup`（公開の sealed class）: `new LinkGroup(LinkKinds kinds)`。`Kinds` は後から変えない。`bool Add(PanelId panel)`・`bool AddPlot(int plot)`・`bool Remove(PanelId panel)`・`bool RemovePlot(int plot)`（足した・外したら真、もうある・ないなら偽）、`IReadOnlyList<LinkMember> Members`
    - `LinkMember`（公開の値の型）: `readonly record struct LinkMember(int Plot, int? Panel)`。`Panel` が null なら「そのプロットのすべてのパネル」で、今描いているパネルに毎回当てる（ファセットの数が変わっても追う）
    - `PlotEngine.Links`（公開の `LinkGroups`）: `Add(LinkGroup)`・`Remove(LinkGroup)`・`Clear()`、`Count` と添字
    - 検査: `kinds` が `None` か名前のないビットを含むと `ArgumentOutOfRangeException`。負のプロットやパネルの番号も `ArgumentOutOfRangeException`。ほかのエンジンに入っているグループを足すと `InvalidOperationException`。エンジンに入ったグループの呼び出しはエンジンを作ったスレッドから（§6.1、外れたら `InvalidOperationException`）。描いていないプロットやパネルの番号は検査しない（下の「消えたパネル」）
    - 1 つのパネルはいくつかのグループに入ってよい。共有は、同じ種類（`LinkKinds` のビットごと）のグループでつながったパネル全体（推移閉包）に広げる。閉包は、グループかその中身が変わった後の最初の入力で作り直し、入力の経路では確保しない（不変条件 3）。グループを変えると、次の入力から効く
  - **ビュー**（決定 2・3・11）: 起点のパネルのビューが変わったら、スケールの空間の範囲（`ViewRange` の原点と差の組。§6.2 の「原点の付け直し」）を、そのままメンバーに写す。`ViewX` は x、`ViewY` は主の y を写し、二次のスケールは I1b のとおり主と同じ割合で動く
    - 写さないメンバー: 軸のスケールの種類（連続・時間・band、変換）が起点と違う軸、polar のパネル、band の軸でカテゴリの並び（順も含む）が起点と違う軸。これは足すときに検査せず（仕様は後から変わる）、フレームで飛ばす。band の並びの比較は計画のコンパイルのときに 1 回で済ませ、フレームではしない。Plotly の `matches` も、同じ `type` の軸だけを合わせ、カテゴリの並びを共有する（`layout.xaxis.matches` の説明）
    - 制約: メンバーの制約（`IViewConstraint` とズームの限界）はメンバーごとに当てる。制約で値が変わっても、起点には戻さない（広げるのは 1 回で、輪にしない）
    - 履歴: リンクで動いたメンバーは、自分の履歴に積まない。戻る・進むは、そのプロットの起点の変化（理由 `History`）として、またリンクで広がる
    - アニメーション: メンバーは、起点と同じ行き先へ同じ時刻で補間する
    - 全体表示: `ResetAll` は、各プロットをそれぞれの全体表示に戻し、リンクで写さない（写すと、最後に戻したプロットの全体表示がほかのプロットに残る。行 I3b の実装、Issue #377 の決定 1）。1 つのパネルの `Reset` は、ほかの変化と同じく写す
    - 追従（行 C4b、Issue #835 の決定 14）: 追記で動いた分は写さない。操作したビューは写すので、リンク先も止まる。`Reset` した軸を写すとき、写した値がリンク先のビューのない範囲と同じなら、リンク先の軸もビューをなくして追従に戻す（決定 27）。違えば、写した範囲で止まる
  - **カーソル**（決定 4）: `Cursor` のグループでは、ポインタの下のパネルの、スケールの空間の位置（x と y）を共有する。各メンバーは、`HoverTool` の設定（§6.5）の向きのとおり、その値の所にクロスヘアを引き、その x で自分のヒットの印を描く。メンバーのヒットは、ツールの `Mode` が `XY` でも `HitMode.X` で求める（決定 4。カーソルの y はメンバーの点の近さを表さない）。`Mode` が null（既定）のとき、メンバーの `Group` を持つ層には印を描かない（Issue #840 の決定 19）。`X` で求めると何千本もの線のすべてに印が付き、起点で選んだ線がメンバーのどの線に当たるかも、カーソルの y からは決まらない。ツールチップは起点のパネルにだけ出し、`PlotEngine.Hover` は起点のヒットだけを返す（メンバーのヒットは描くだけで、`HoverChanged` も出さない）。x の種類が違うメンバーには縦の線も印も、y の種類が違うメンバーには横の線も描かない。band の軸でカテゴリの並び（順も含む）が起点と違えば、その軸の種類が違うものとして扱う（決定 11。値はカテゴリの番号なので、並びが違えば別のカテゴリに当たる）。polar のパネルには描かない。起点にクロスヘアを描かないとき（ホバーのツールがない、ポインタがパネルの外）は、メンバーにも描かない。メンバーのヒットは、ホバーを描くフレームのたびに求める（メンバーの `HitTest` は p99 0.0035 ms 以下で、毎フレームでも軽い。ポインタが動いたときと全部を描き直すフレームを含むので、起点のヒットより遅れることはない。行 I3b の実装、PR #379 のレビュー）。Bokeh も、プロットの間でクロスヘアのツールを結べる（「Linking behavior」の「Linked crosshair」）
  - **選択**（決定 5・12）: `Selection` のグループでは、起点の選択の述語（`Selection2D` の `X`・`Y`・`Polygon`）をメンバーに広げる
    - 別のプロットのメンバー: そのプロットのメンバーのパネルの `Selection` として持たせ、`SelectionChanged` をそのプロットごとに出す。X の範囲の `Y` は、メンバーのパネルの今の y 全体。1 つのプロットに複数のメンバーのパネルがあれば、（プロット、パネル）の順で最初のパネルに持たせ、残りは次の項と同じに当てる
    - 同じプロットのほかのメンバーのパネル（ファセット）: 選択は 1 つのまま、述語をリンクした各パネルにも当てる。強調も、`SelectedRowsAsync` の行も、それらのパネルの分を含む（ファセットの元の行に直して合わせる、上の「行の集合」）
    - `Points`（クリックした行）は、表が違えば意味がないので広げない
    - 写さないメンバー: 述語の軸（矩形と投げ縄は x と y、X の範囲は x）の種類が起点と違うもの、その軸が band でカテゴリの並び（順も含む）が起点と違うもの（決定 11。述語はカテゴリの番号の空間なので、並びが違えば別のカテゴリを選ぶ）、polar のパネル（選択も polar を選ばない）
    - 起点の選択を消すと、メンバーの選択も消す。コードからの `Select` も入力と同じく広げる。`ClearSelection()` は今のまま、全部のプロットの選択を消す
    - グループやメンバーを外しても、同じプロットのほかのパネルへの当て方は、そのプロットの選択が次に変わるまで残す。別のプロットへの写しが値として残るのと同じで、「グループを変えると、次の入力から効く」とも合う（行 I3b の実装、Issue #377 の決定 3、オーナーの決定）
    - 仕様の写像が変わって起点のプロットの選択が消えたとき（行 I3a）は、メンバーの選択を残す。メンバーの述語は、メンバーの写像ではまだ正しいためである。プロットごとに選択が消えるのはこの場合だけで、ほかの消し方（`ClearSelection()`、`Escape`）は全部のプロットを消す（行 I3b の実装、Issue #377 の決定 2、オーナーの決定）
  - **知らせの順と再入**（決定 10）: 起点の `ViewChanged` が先で、メンバーは（プロット、パネル）の順に 1 回ずつ（理由 `Link`）。`SelectionChanged` も同じ順。ファセットの共有する軸（I1b）とリンクを合わせた閉包の中で、各パネルは 1 回だけ動く。広げている途中にハンドラーが `SetView` や `Select` を呼んだら、今の広げが終わってから、それを新しい起点として広げる（入れ子にしない）。待っている変化はパネルごとに 1 つで、同じパネルの次の変化は前のものを置き換える
  - **消えたパネル**（決定 6）: 仕様が変わってメンバーのパネルが描かれなくなっても、グループに残す。描かれない間は飛ばし、また描かれたら効く。効くのは、また描かれた後に、グループのほかのパネルのビューや選択が次に変わったときからで、描かれ直したときには何も写さない（グループには決まった起点がないので、その時点ではどのパネルの値を写すかが決まらない。PR #374 のレビュー、オーナーの決定）

### 6.5 ツール

**ツールの枠と割り当て（行 I1a）**

- **`IPlotTool`**: ツールはこの公開のインターフェースを実装する。`OnPointer`・`OnWheel`・`OnKey`・`OnGesture` はイベントと `ToolContext` を受け、`ToolResult`（`Ignored`・`Handled`・`Capture`・`Release`）を返す。`Capture` を返したツールは、`Release` を返すか取り消されるまで、ポインタのイベントをすべて受ける（ドラッグがパネルや描画先の外へ出ても）。`Cancel(context)` は、`Escape`、ポインタの `Cancel`、仕様の写像の変化（§6.2）、ツールを外したときに呼ばれ、ツールは自分の状態を捨てる。`Overlay(RenderList list, ToolContext context)` は、ポインタを掴んでいるツールが重ねて描くもの（矩形ズームの枠）を、その間の毎フレームのデータと軸の後に記録する（掴まずに描くもの、行 I2b のクロスヘアは、ツールの `Overlay` でなく、エンジンがホバーの状態から描く（下の「ホバー」）。PR #275 のレビュー）。重ねて描くものを変えたら `context.RequestFrame()` を呼ぶ
- **`ToolContext`**: `PlotEngine` が 1 つ持って使い回す（入力ごとに確保しない）。ポインタの下の場所（`HitArea`、§6.3）、パネルの矩形、画素とスケールの空間の変換（`PixelToView` は x と y の 1 点の `ViewRange` の組を返す。`ViewToPixel` はその逆で、`PlotEngine` にも同じ口がある。原点と差の組、§6.2。行 K1 から、3D のパネルにはどちらも `ArgumentException` を投げる。§13.8 の「行 K1 の操作」）、ビューの操作の API（`Views`、§6.2）、`TimeProvider`、設定（`Options`）、倍率、テーマ（重ねて描く色）を持つ。`IPlotTool` の 6 つのメソッドは既定の実装（`Ignored` か何もしない）を持ち、自前のツールは使うものだけを書く。入力の形は `InputGesture`（種類は `InputGestureKind`）で表す。ホイールとピンチと 2 本指スクロールのように履歴でまとめる操作のため、`ViewOperations.ZoomAt` と `Pan` は `group` の引数を持つ（自前のツールも組み込みと同じことができる。行 I1a の実装、Issue #274）
- **送り方**: ポインタを掴んでいるツールがあれば、そのツールに送る。なければ割り当ての表を上から見て、入力の形と場所の種類が合う項目のツールかコマンドを順に呼び、最初に `Ignored` 以外を返したもので止める。どれも使わなければ、`OnPointer` などは偽を返す（§6.1）。押してから `DragThreshold`（既定 4 DIP）動くまではクリックで、それを超えたらドラッグとして送る。注釈の上の場所は `Panel | Annotation` なので、表の上の項目から順に、`Annotation` を名指す項目にも `Panel` を名指す項目にも合う（行 I4a）
- **`InputBindings`**: `PlotEngine.Bindings` は `InputBinding` の並びで、各項目は入力の形（`Drag(button)`・`Click(button, count)`・`Wheel`・`Key(key)`・`Pinch`・`Scroll`、行 I2b から `Move`: ボタンを押さないポインタの移動）、修飾キー、場所の種類の組（`HitArea` の種類のフラグ）と、ツールかコマンド（`ViewCommand`: `Reset`・`Back`・`Forward`・`ZoomIn`・`ZoomOut`・`PanLeft`・`PanRight`・`PanUp`・`PanDown`・`CancelTool`、行 I3a から `ClearSelection`、行 I4b から `ClearMeasurement`。`CancelTool` は進行中のツールがなければ使わず、表の次の項目に回るので、`Escape` は取り消す道具がないときに選択を消す）を持つ。アプリは `Clear`・`Add`・`Insert`・`Remove` で変え、空にすれば対話をすべて止められる。`InputBindings.CreateDefault()` は下の既定の表を返す
- **既定の表**（行 I1a。Plotly と matplotlib の既定の操作に合わせた）:

| 入力 | 修飾キー | 場所 | 動き |
| --- | --- | --- | --- |
| 左ドラッグ | なし | パネル | パン（両軸） |
| 左ドラッグ | なし | 軸 | その軸だけのパン |
| 右ドラッグ、左ドラッグ | なし、`Control` | パネル | 矩形ズーム（離したときに枠をビューにする。縦か横の幅が 4 DIP 未満なら、その軸は変えない） |
| ホイール | なし | パネル | カーソルを中心に両軸のズーム（1 目盛りで `WheelZoomFactor` 既定 1.2 倍） |
| ホイール | なし | 軸 | その軸だけのズーム |
| ピンチ | なし | パネル | ピンチの中心で両軸のズーム（倍率はピンチの比） |
| 2 本指スクロール | なし | パネル | パン |
| 左ダブルクリック | なし | パネル・軸 | 全体表示（`Reset`） |
| 移動（ボタンなし） | なし | パネル | ホバー（`HoverTool`、行 I2b） |
| 矢印 | なし | どこでも | ビューの幅の `KeyPanFraction`（既定 0.1）だけパン |
| `Plus`・`Minus` | なし | どこでも | ビューの中心で `KeyZoomFactor`（既定 1.25）倍の拡大・縮小 |
| `Home` | なし | どこでも | 全体表示 |
| `BrowserBack`・`BrowserForward`、`Alt` と左右の矢印、ボタン `X1`・`X2` | | どこでも | 戻る・進む |
| Shift と左ドラッグ | `Shift` | パネル | 矩形の選択（`SelectionTool`、行 I3a） |
| Shift と左ドラッグ | `Shift` | x 軸 | X の範囲の選択（ブラシ、行 I3a） |
| Shift と Alt と左ドラッグ | `Shift`・`Alt` | パネル | 投げ縄の選択（行 I3a） |
| Shift と左クリック | `Shift` | パネル | 当たった点を選択に足す（行 I3a） |
| 左ドラッグ | なし | 注釈 | ドラッグできる注釈を動かす（`AnnotationTool`、行 I4a。注釈の上は `Panel` の項目にも合うので、同じ左ドラッグのパンより前に置き、先に合わせる。§6.3） |
| `Escape` | なし | どこでも | 進行中のツールを取り消す。なければ選択を消し、なければ計測を消す（表の 3 つの項目: `CancelTool`、`ViewCommand.ClearSelection`、`ViewCommand.ClearMeasurement`。それぞれ消すものがなければ使わず、次の項目に回る。アプリはどれも外せる、行 I3a・I4b） |
| 左ドラッグ | なし | 3D のパネル（`Panel3D`） | ターンテーブルの回転（`OrbitTool`、行 K1。同じ入力のパネルの項目より前に置く。§13.8 の「行 K1 の操作」） |
| 右ドラッグ、中ドラッグ | なし | 3D のパネル（`Panel3D`） | x・y・z の範囲のパン（`PanTool`、行 K1。矩形ズームの項目より前に置く） |
| `1`・`2`・`3`・`4` | なし | どこでも | 3D のパネルの決まった視点（上・前・横・等角。`ViewCommand.ViewTop`・`ViewFront`・`ViewSide`・`ViewIsometric`、行 K1）。最後に操作したパネルが 2D なら使わない |

- **組み込みのツール**（公開の型）: `PanTool`（パネルで両軸、軸で 1 軸）、`RectangleZoomTool`（枠を重ねて描く。枠の色はテーマの `Foreground` の 15 % の塗りと 1 DIP の線）、`WheelZoomTool`（ホイールとピンチ）、`SelectionTool`（行 I3a、§6.4。矩形・X の範囲・投げ縄のドラッグと、クリックの点）、`OrbitTool`（行 K1、3D のパネルのターンテーブルの回転。ドラッグの間に `Rotate` を呼び、重ねて描くものはない。§13.8）。キーボードとダブルクリックはコマンドで、ツールの状態を持たない。組み込みのツールも、自前のツールと同じく `IPlotTool` で、ビューの操作の API だけを呼ぶ
- **設定**: `PlotEngine.Options`（`InteractionOptions`）が、次の値を持つ。範囲の外の値は `ArgumentOutOfRangeException`。既定の値の出どころは次のとおり（PR #267 のレビュー）
  - `DoubleClickTime` 500 ms・`DoubleClickDistance` 2 DIP: Windows の既定（§6.1）
  - `DragThreshold` 4 DIP: Windows の既定の `SM_CXDRAG`・`SM_CYDRAG`（押した点から左右と上下に 4 画素。この機械で読んだ値も同じ）
  - `WheelZoomFactor` 1.2: 決めた値。5 目盛り（Windows の既定の 1 回の回し方で出やすい量）で約 2.5 倍、13 目盛りで約 10 倍になり、1 目盛りの変化が目で追える。ほかのライブラリの値は確かめていない
  - `KeyPanFraction` 0.1・`KeyZoomFactor` 1.25: 決めた値。矢印 10 回でビューの幅 1 つ分動き、`Plus` 3 回で約 2 倍になる
  - `ZoomAnimation` 150 ms: 決めた値。60 Hz で 9 フレームで、動きが見えて、続けて回すホイールを待たせない長さ
  - `WheelGroupGap` 300 ms: 決めた値。続けて回すホイールの目盛りの間（数十 ms）より十分長く、回し直し（数百 ms 以上空く）と分けられる
  - `HistoryDepth` 100: 決めた値。1 項目はプロットの全パネルのビューである。2D のパネルは 4 つの軸（行 I1b）の範囲で 4 × 24 バイト、行 K1 の 3D のパネルは x・y・z の範囲 3 × 24 バイトとカメラ（方位角・仰角・視野角の `double` 3 つ）24 バイトで、どちらも 96 バイトである。今の実装の 1 パネル分（internal の `PanelDomains`、4 つの範囲と印の 1 バイト）は 104 バイトなので、256 パネルでも 100 項目で約 2.7 MB（256 × 104 × 100 バイト）。3D のパネルを同じ 1 パネル分に入れても、範囲 1 つ分の場所にカメラが入るので、大きさは変わらない（Issue #509 の決定 7、PR #520 のレビュー）
- 投げ縄・注釈・計測は、同じ枠の上に、それぞれの行（投げ縄は I3a の `SelectionTool`、注釈は I4a の `AnnotationTool`、計測は I4b）でツールとして足す

**注釈と計測のツール（行 I4a と I4b）**

行 I4 は、注記と注釈の行 I4a と、計測の行 I4b に分けた（Issue #382 の決定 1。計測はデータの層に触れ、計測も別である）。

- **注釈（行 I4a、Issue #382）**: 線・矩形・テキスト・マーカーを仕様（§4.1 の `PlotSpec.Annotations`）に持ち、データの座標（`Data`・`Data2`）かパネルの中の割合（`Panel`）に、軸ごとに固定する（要件 I-5）
  - **`AnnotationTool`**（公開の型、`IPlotTool`、決定 9）: 既定の割り当ての「左ドラッグ・修飾キーなし・`Annotation`」で、押した注釈を掴む。ドラッグの間、注釈の全体を動かす。各軸は、`Data` と `Data2` ならポインタの画素の差をそのスケールの値の差（`PixelToView` の差、原点と差の組）で、`Panel` なら画素の差をその軸の画面の向きのパネルの大きさで割った割合で動く。flip では、`Data` も `Panel` も画面の縦が x になる。polar の `Data` は、各点を画素へ写してから画素の差だけ動かし、スケールへ戻す。大きさを変える操作は作らない（要件の外）。`Escape` と取り消しでは、掴む前の値に戻す。ドラッグの間は `Overlay` に何も描かず、動かした値で残す層を描き直す（§5.4）
  - **動かした値**（決定 10）: エンジンは、動かした値をプロットと注釈の番号ごとに持って描く。`AnnotationSpec PlotEngine.Annotation(int plot, int index)` は、動かした値か、なければ仕様の値を返す（描いていないプロットや番号の外は `ArgumentOutOfRangeException`）。新しい仕様の同じ番号の注釈が、前と同じオブジェクト（参照が同じ）なら動かした値を残し、違うオブジェクトなら仕様の値に戻る。アプリが動かした値を書き戻した仕様（新しいオブジェクト）も、注釈に触れずに作り直した仕様（`with { Data = ... }`、同じオブジェクト）も、このとおりに扱える
  - **知らせ**（決定 10）: `event Action<int, int>? PlotEngine.AnnotationChanged`（プロット、番号）を、ドラッグを離して値が変わったときに 1 回出す。ドラッグの途中と、取り消しでは出さない
  - **見た目の既定**（決定 12）: 色はテーマの `Foreground`、線と矩形の縁は 1 DIP、矩形は塗りなし、テキストは `TickLabelSize` で左下揃え、マーカーは円で半径 4 DIP
  - **不変条件 12**: 注釈は仕様のモデル（§4.1）で、層の X と Y のチャネルと同じく x と y を持つ。不変条件 12 が言う公開の契約（座標系・ビュー・描画 IR・ヒットテスト・空間索引）ではない。エンジンの口が受け渡すのは仕様の値（`AnnotationSpec`）と番号だけで、ヒットテストの `HitArea` が足すのも番号だけである。3D の注釈（§13）は、z を持つ注釈の型を足す
- **計測（行 I4b、Issue #390）**: 2 点の差（Δx・Δy・傾き）と、範囲の統計（件数・平均・最小・最大）（要件 I-6）
  - **`MeasureTool`**（公開の型、`IPlotTool`、決定 1・6）: `Kind`（`MeasureKind` の `Points`・`Range`）で形を選ぶ。`Points` は、パネルの上で押した点から離した点までのドラッグで 2 点を測る。`Range` は、ドラッグの x の範囲で統計を測る。ドラッグの間も結果を書き換え、取り消し（`Escape`、ポインタの `Cancel`）では計測を消す（行 I4b の実装、Issue #394 の決定 3）。既定の割り当てには入れない（左ドラッグはパン、Shift は選択、Control は矩形ズームに使われ、空いた組がない）。アプリが `InputBindings` に足す。polar のパネルでは測らない（選択と同じく、画素が軸に沿わない）
  - **値の型**（決定 7）: 選択（§6.4）と同じく、抽象の `Measurement`（公開の型、変わらない値。`Kind`・`Panel`）と、2D の中身の `Measurement2D` に分ける。不変条件 12 の例外は増やさない
    - `Points`: `From`・`To`（スケールの空間の点、`ViewRange` の組）と、`DeltaX`・`DeltaY`・`Slope`（`double`、データの単位）。作る口は `Measurement2D.OfPoints(panel, from, to)` と `OfRange(panel, x)` で、差と統計はエンジンが `Measure` で受けたときに求めて埋める（行 I4b の実装、Issue #394 の決定 4）
    - `Range`: `X`（`ViewRange`）と `Statistics`（`ReadOnlyMemory<SeriesStatistics>`）
    - `SeriesStatistics(int Layer, int Series, long Count, double Mean, double Min, double Max, bool Provisional)`（公開の値の型）: y だけの値で、2 次元を前提にしない。`Count` が 0 なら、`Mean`・`Min`・`Max` は NaN
  - **Δ の単位**（決定 5）: データの単位。変換の軸（log など）は、スケールの空間から戻したデータの値の差。時間の軸の Δx はナノ秒などの軸の単位の差で、表示では時間の長さとして秒で書く（「Δx: 2 s」。行 I4b の実装、Issue #394 の決定 1）。`Slope` は Δy / Δx で、時間の軸では y の単位 / 秒。Δx が 0 なら `Slope` は NaN
  - **統計**（決定 2・3・4・10）: x の範囲 [a, b] に入る行の y の、件数（有限の値の数）・平均（`double` で足す）・最小・最大
    - 出す層: ピラミッドを持つ系列の層（line・step・area・band）。系列ごとで、分けた層はカテゴリごと、ファセットは測ったパネル。band は上と下の 2 本を別の系列（`Series` 0 と 1）として、area は値の線の y。Stat の層（density・smooth の線など）と積み上げた系列は、選択の行の集合（§6.4）と同じく派生の表の y（積み上げは積んだ後の、描いた線の値。各側の外側の縁で、番号は §6.3 の積み上げの系列の番号、Issue #361）で出し、`Layer` は仕様の層の番号（PR #391 のレビュー、Issue #390 の決定 15、オーナーの決定）。棒・散布・rule・text・image などは出さない。カテゴリの x の line と step も、rule と text と同じく出さない（行 R3e1、Issue #800 の決定 6）。二次の x の層（`SecondaryX`）は、測った範囲が主の x のスケールの空間なので出さない（行 I4b の実装、Issue #394 の決定 2）
    - 求め方: 行の区間は x の二分探索（等間隔なら計算、§3.3）。範囲に完全に含まれるチャンクは、チャンクの統計（件数・和・min・max）を読むだけでピラミッドを降りない。両端のチャンクは、min / max をピラミッドの区間の問い合わせ（§3.3）で、和と件数を含まれる水準 3 のバケットの和（§3.3）と NaN でない値の数と、半端の元の値（高々 2 × 4,096 個）で求める。チャンクを 1 度回る（行 I4b の実装の計測で、チャンクごとにピラミッドを降りると 4 本で p99 6.7 ms になった）。O(チャンクの数 + log N + 8,192)
    - 暫定: できていないピラミッドやチャンクの統計は計算せず、できているものだけで答えて `Provisional` を立てる（不変条件 4、perf の規則）。層をフレームの外で作っている間（行 W1b2）は、ヒットテストと同じく空で答え、次の全部を描き直すフレームで求め直す（PR #395 のレビュー）
  - **エンジンの口**（決定 8）: `Measurement? PlotEngine.Measurement`、`event Action? MeasurementChanged`、`void Measure(Measurement measurement)`（コードから測る。ツールと同じ知らせ。検査は選択の `Select` と同じ形: 描いたパネル、polar でない、種類と中身の組、有限、範囲の幅と 2 点の軸ごとの差が `double` で有限。§4.8 の「範囲の幅」）、`void ClearMeasurement()`、`int PlotEngine.Statistics(PanelId panel, ViewRange x, Span<SeriesStatistics> results)`（UI のスレッドで、確保しない。呼び手の span に書き、見つけた数を返す。足りなければ書けた分だけ書く。`HitTest` と同じ形）。計測はエンジンに 1 つで、新しく測ると置き換える
  - **残り方と消え方**（決定 9）: 次に測るまで残す。ズームとパンでも残す（スケールの空間）。`Escape` の 3 つめの項目 `ViewCommand.ClearMeasurement` と、仕様の写像の変化（§6.2 でビューが落ちるとき）で消して知らせる。範囲の統計は、全部を描き直すフレーム（データの版、暫定の表示が解けたとき）で求め直し、値が変わったら知らせる。`Measurement2D` は変わらない値なので、値が変わって知らせるときだけ新しいオブジェクトを作る（アプリが持った結果は後から書き換わらない）。マウスだけのフレーム、ズーム、パンでは作らない（PR #391 のレビュー、Issue #390 の決定 16、オーナーの決定）
  - **描き方**（決定 6・11）: 毎フレーム描く層（§5.4）に描く。`Points` は 2 点を結ぶテーマの `Foreground` の 1 DIP の線と、両端にホバーと同じ印。`Range` は x の範囲を `Foreground` の 15 % で塗る（選択の X の範囲と同じ）。結果は、ツールチップと同じ見た目の箱を、終わりの点の右下に置く（パネルの外にはみ出す向きは反対側）。終わりの点は描くたびに今のビューで画素へ写すので、ズームとパンの後も箱は終わりの点に付く。band の x 軸の Δx は、カテゴリ名でなく数で書く（PR #395 のレビュー）。統計の件数は整数のまま書き、100 万件以上でも指数にしない（PR #395 のレビュー、Issue #397）。中身は 1 行 1 項目（`Points` は「Δx: …」「Δy: …」「slope: …」、`Range` は「系列名: n=…, mean=…, min=…, max=…」）を 1,024 文字の書き先に書き、入りきらない系列は「… (n more)」の 1 行。値の書式はツールチップと同じ（軸の目盛りの書式、§6.5 の「ツールチップ」）
  - **`MeasureFormatter`**（決定 11）: `delegate bool MeasureFormatter(Measurement measurement, Span<char> destination, out int charsWritten)`。`MeasureTool.Format` に置けば中身を書き換える。偽を返せば箱を描かない。書いた長さが 0 から書き先の長さの外なら、`RenderFrame` が `InvalidOperationException`（ツールチップの書式と同じ）
- ツールチップの中身は利用者のデリゲートで変えられる。既定は系列名・x・y。`Group` か `ColorBy` で分けた line と step は、系列名にカテゴリの名前を添える
- **ホバー（行 I2b、Issue #347）**:
  - **`HoverTool`**（公開の型、`IPlotTool`）: ボタンを押さないポインタの移動（`Move`）で `PlotEngine.HitTest`（§6.3）を呼ぶ。既定の割り当て（`InputBindings.CreateDefault`）に入り、外せばホバーは止まる（決定 2・3）。外したツールのヒットは、次に全部を描き直すフレームで空になる（行 I2b の実装）
    - 移動を受けたホバーのツールがなかったとき（ボタンを押したままの移動、修飾キーや場所が割り当てに合わない移動）も、ホバーを空にする（行 I2b の実装）
    - 移動には `Ignored` を返す。見るだけで、移動を消費しない。そのため、表で後ろにある移動のツールも移動を受ける
    - ほかのツールがポインタを掴んでいる間（パンや矩形ズームのドラッグ）は、移動はそのツールにしか送られない。エンジンは、掴みが始まったときにホバーを空にする。止まったクロスヘアが、動くデータの上に残らないためである
  - **描く道**: `HoverTool` はヒットを持つだけで、描かない。クロスヘア・印・ツールチップは、エンジンがホバーの状態と `HoverTool` の設定から、毎フレーム描く層に描く（§5.4）。ツールの `Overlay` は使わない
  - **描き直したフレーム**: 全部を描き直すフレーム（ズーム、パン、データの版、暫定の表示が解けたとき）では、エンジンが最後のポインタの位置でヒットテストをし直す。マウスを動かさなくても、ズームの後や、ピラミッドができた後に、古いヒットや暫定のヒットが残らないためである（PR #348 のレビュー）
  - **既定の形**（決定 3）: `HitMode.X`、縦のクロスヘア（パネルの高さいっぱい、テーマの `Foreground` の半透明の 1 DIP の線）、各系列のヒットの点の小さな丸の印（系列の色）、ツールチップ
  - **`Group` を持つ層の既定**（行 R3g、Issue #840 の決定 16・17、Issue #866）: `Mode` を指定しないとき、`Group` を持つ line と step は、半径 `Radius` の中でカーソルに最も近い線 1 本だけに答え、半径の中に線がなければ答えない。ほかの層は、同じ図に `Group` の層があっても `HitMode.X` のままである
    - 1 本を選ぶのは層ごとで、`Group` の層が 2 つあれば 1 本ずつ答える。ファセットでは、カーソルの下のパネルの線だけから選ぶ。距離が等しい系列は、後に描く（上に重なる）ほうを選ぶ
    - 見つけた距離まで半径を狭めながら、系列を順に調べる。残りの系列は、それより近い線があるかだけを調べればよい。1 画素列に多くの行がある系列では、`XY` の探索と同じく、見つけたものより半画素以上近づけない範囲は降りない（§6.3）。選んだ線までの距離は、最も近い線までの距離から半画素の内である
    - 近さは、点（行）ではなく、描く線そのものまでの距離である（Issue #840 の決定 17）。line は隣り合う行を結ぶ線分、step は `StepMode` のとおりの踏み面と蹴上げ（`Middle` は、2 つの x のデータの単位での真ん中で折れる）を測る。両端が半径の外やパネルの外にある線分が、カーソルの近くを通るときも答える
    - 答える行・x・y は、見つけた線分（step では隣り合う 2 行の間の段）の 2 つの端の点のうち、カーソルに近いほうのものである。等しければ前の行を答える。印もその点に描き、点がパネルの外なら描かない。`SeriesHit.Distance` は線までの距離である
    - y が NaN か、写せない値（log の 0 以下など）の行は線を切り、その両側の行の間には線分がない。両隣とつながらない行は何も描かないので、答えない
    - 範囲の最小か最大が写せないとき（log の軸で 0 以下の値を含む範囲）は、その側へ限りなく伸びた箱とみなし、もう一方の端で枝刈りする。写す関数は単調に増えるので、残りの値はその端を越えない。`XY` の探索も同じである
    - 限界（Issue #840 の決定 22）: 写せない値の側（log の軸では値の小さい側）にカーソルがあるときと、1 行おきに NaN の系列では、半径の x の窓の行をすべて読む。利用者の変換で、範囲の最小も最大も写せないときは、カーソルがどちら側にあっても枝刈りできず、同じくすべて読む。時間は行数に比例し、1 系列 2e7 行の全体表示で最大 4.6 ms である（`docs/benchmarks/r3g-group.md`）
    - クリックで点を選ぶ `SelectionTool` は、`Group` の層でも点までの距離の `XY` で選ぶので、ホバーが名指す線と違う線を選ぶことがある。行 R3g の残りで、ホバーと同じ線を選ぶようにする（Issue #840 の決定 21）
    - カテゴリの x では、最後の記録が描いた点（§6.3 の「カテゴリの x の line・step」）の間に引いた線を、同じように測る
    - 点までの距離で測るのは、`PlotEngine.HitTest` と、アプリが指定した `Mode` である。どちらも変えない
    - 指定した `Mode` はすべての層に効き、系列ごとに答える。`XY` を指定すれば、半径の中の線がすべて並ぶ
    - 「指定しない」を表すために、`HoverTool.Mode` の型を `HitMode` から `HitMode?` に変え、既定を `X` から null にした。新しい公開の名前は足さない（Issue #840 の決定 19）。型を変えずに指定の有無を内部で覚える形では、`Mode` がどちらの場合も `X` を返して見分けられず、既定にも戻せない
  - **設定**: `HitMode.XY`（半径の既定は 8 DIP）、クロスヘアの向き（なし、縦、横、両方）、印の有無、ツールチップの有無
    - 行 I2b の実装（Issue #351）の名前: `Mode`（`HitMode?`、既定は null。行 R3g より前は `HitMode` で既定 `X`。上の「`Group` を持つ層の既定」）、`Radius`（DIP、有限で 0 以上、既定 8）、`Crosshair`（`HoverCrosshair` の `None`・`Vertical`・`Horizontal`・`Both`、既定 `Vertical`。画面の縦と横で、flip でも向きは変わらない）、`Markers`・`Tooltip`（既定は真）、`TooltipFormat`（`TooltipFormatter?`、既定 null）。名前のない列挙の値、負・NaN・∞ の半径は `ArgumentOutOfRangeException`
    - リンク（行 I3b）: `Cursor` のリンクのメンバーにも、同じ設定でクロスヘアと印を描く。ツールチップは起点のパネルだけ（§6.4 の「リンク」）
    - 描き方（行 I2b の実装）: クロスヘアはポインタの画素の列（行）を通る。印は、各ヒットの x と y の点に、系列の色の半径 3.5 DIP の円を、パネルの背景の色の半径 4.5 DIP の円の上に描く（線の上でも見えるように）。系列の色は、線は線の色、area と band は塗りの不透明の色、分けた層はカテゴリの色、積み上げの層は群の色、Stat の層はその Stat が描く層の色。パネルの外に出る印は描かない
    - 散布の索引の道（行 R3c、Issue #471 の決定 1・10）: 生の点のヒットの印は上の点の印のままで、置く画素は頂点シェーダと同じ量子化で求めた、描いた位置である（§6.3 の「散布の索引の道」）。密度の領域のヒット（`Row` が −1）の印は、そのビンの枠（ビンの矩形の縁の線）である。点と同じ丸の印にすると、そこに点があるように見える。枠の画素は、描画が使ったビン（選んだ水準のタイルのビン、祖先のタイルのビン、葉の塗りのセル、粗い密度のビン）の矩形を、今のビューで写したものである
  - **状態**（決定 2）: エンジンが最後のヒットを持つ。変わったら `PlotEngine.HoverChanged` を出し、`ReadOnlySpan<SeriesHit> PlotEngine.Hover` で読ませる（確保しない）。ポインタがパネルの外へ出たとき、ホストがポインタの外出を伝えたときは、ヒットを空にする
    - 「変わった」は、`Distance` を除いたヒットの並びが違うことである（行 I2b の実装）。同じ行の上でポインタが動いても知らせない。ポインタが動くたびにフレームは要求する（クロスヘアが動くため）
  - **ツールチップ**（決定 4）:
    - 既定の中身: 行の並びで、1 行は「系列名: x, y」。系列名は層の `Label`、なければ Geom の名前（`Describe` と同じ）。値は、その軸の目盛りのラベルと同じ書式（行 W1c の `Describe` の端の書き方）
    - 分けた層の名前（行 R3g、Issue #840 の決定 15・18、Issue #866）: `Group` か `ColorBy` で分けた層は、Geom によらず、系列名の後にカテゴリの名前を括弧で添える。塗りを `FillBy` で分けた層は、塗りのカテゴリの名前を添える。Stat が描く層も、積み上げ（正の側と負の側）も、band と errorbar（下の端と上の端）も、索引の道の散布と密度の領域も同じである

      | 層 | 1 行 |
      | --- | --- |
      | 分けない | `load: 4, 20` |
      | `Group` | `load (s17): 4, 20` |
      | `ColorBy` | `load (red): 4, 20` |
      | 両方 | `load (red, s17): 4, 20`（色、グループの順。系列の番号と描く順と同じ） |
      | ラベルなし | `line (s17): 4, 20`、`bar (red): 4, 20`、`error bar (red): 4, 20` |

      欠け（番号が −1）の行はどの系列にも入らず、カテゴリの列は空の名前を断るので、名前のない系列はない。ファセットのパネルの名前は書かない（帯に出ている）。数の列の `ColorBy` は層を分けないので、名前を添えない。`ShapeBy` の名前も添えない（散布の索引の道は形でも層を分けるが、CPU の道と同じ行を書く）
    - 散布の密度の領域のヒット（行 R3c、Issue #471 の決定 10）: x と y はビンの中心で、その後に「n = 点の数」（`SeriesHit.Count`）を書く。点の数は整数のまま書く（計測の件数と同じ、§6.5 の「描き方」。Issue #471 の「設計を書きながら決めた細部」）。密度のビンと別の層の点が同時に当たったら、今の複数の系列の形で両方を 1 行ずつ並べ、点の行を先に書く（決定 15、§6.3）
    - 利用者のデリゲート `TooltipFormatter` は、ヒットの並びを受け、行を書く。温まった後に確保しない形（文字列を返さず、渡した span に書く）にした。行 I2b の実装（Issue #351）の形は `delegate bool TooltipFormatter(ReadOnlySpan<SeriesHit> hits, Span<char> destination, out int charsWritten)` で、`TickFormatter` と同じ並び。書き先は `HoverTool.TooltipLength`（1,024 文字）で、行の間は改行。偽を返せばツールチップを描かない。書いた長さが 0 から書き先の長さの外なら、`RenderFrame` が `InvalidOperationException` を投げる（目盛りの書式と同じ）
    - 値の書き方（行 I2b の実装）: 数の軸は目盛りのラベルの小数の数に、表せないときは 3 桁まで足す（`Describe` の端と同じ）。log と symlog は有効数字 3 桁。利用者の `NumericFormat` があればそれ。time の軸は目盛りのうち最も細かい区切りの書式か利用者の `TickFormat`。書式が書けない値（NaN、年の範囲の外、利用者の書式の偽）は `G6`。カテゴリの軸に載る系列の層はない（線・step・area・band の x はカテゴリにならない）ので、カテゴリ名の書き方は、棒などの要素のヒットを足す行 I2c で足す。行 I2c では、カテゴリの軸の値をカテゴリ名で書く（Issue #355 の決定 8。値はカテゴリの番号で、範囲の外は `G6`）
    - 置き場所はカーソルの右下で、パネルの外にはみ出す向きは反対側に置く。色はテーマ（`Background` の箱に `Foreground` の文字）
    - 寸法（行 I2b の実装）: カーソルから右と下へ 12 DIP、文字の周りに 4 DIP、文字はテーマの `TickLabelSize`・`FontFamily`・`Locale`、箱の縁は `Foreground` の 25 % の 1 DIP の線
    - 文字の整形は、整形のキャッシュ（行 I1c）を通し、温まった後は確保しない

### 6.6 テストのしやすさ（行 I1a）

対話の不具合は、入力の順と時刻に依り、手で再現しにくい（Issue #266、オーナーの指摘）。設計で次の 3 つを約束する。

1. **GPU に依らない**: 入力・割り当て・ツール・ビューの操作の API・場所の当たり判定は、配置の結果（パネルと軸の矩形、§4.6）とスケールの写像だけを読む。`PlotEngine` はどの `IGpuBackend` でも動き、Core のテストは描かない偽のバックエンド（Core のテストの `CountingBackend`）と偽の文字のバックエンドで、Linux でも動く
2. **決まった結果**: 入力は呼んだスレッドでその場で処理し（§6.1）、時刻は `TimeProvider` とイベントの時刻だけから取る（不変条件 8）。同じ入力の列と同じ時刻の進め方なら、いつも同じビュー・同じイベントの順・同じフレームの要求になる
3. **状態で確かめる**: テストは画素ではなく、状態（ビュー、ツールの状態、出たイベントとその順、要求したフレームの数、履歴）で確かめる。画素は、重ねて描くもの（矩形ズームの枠）の WARP のゴールデン画像を少しだけ持つ

道具（`HyperPlot.Testing`、公開。アプリのテストも使う）:

- **入力の台本**（`InputScript`）: 操作を順に書き、`PlotEngine` に流す。位置は画素（`ScriptPoint.Pixel(x, y)`）か、データの座標（`ScriptPoint.Data(panel, x, y)`。流すときに今のビューで画素に直す）で書く。操作は `Move`・`Press`・`Release`・`Drag(from, to, button, steps)`・`Click`・`DoubleClick`・`Wheel(at, notches)`・`Key`・`Pinch`・`Scroll`・`Wait(TimeSpan)`。`Run(engine, advance)` は、各イベントの時刻を `advance`（時刻を進めるデリゲート。テストの偽の `TimeProvider` の `Advance` を渡す）で進めた時刻にして流し、フレームの要求があれば `RenderFrame` を呼ぶ（呼ばない設定も持つ）。1 つのステップはホストの tick である。台本がホストとして tick をどう扱うかは、行 R3b4 の tick の形で決めた: 台本は tick の印を渡さないので、`RenderFrame` は tick を飛ばさず、呼んだら必ず描く（§8.4 の「飛ばすもの」、不変条件 11）。PR #705 の形では、エンジンが tick を飛ばしたフレーム（§7.1 の「tick を飛ばす」）を次のステップで描き、最後のステップのフレームが、`Run` が戻るときにまだ飛ばしたままでありえた（限界。PR #705 のレビュー）。`HyperPlot.Testing` は Core だけを参照するので、偽の `TimeProvider` の型には依らない
- **入力の記録と再生**（要件 I-9）: `PlotEngine.StartRecording(TextWriter)`・`StopRecording()`（Core）は、受けた入力を 1 行に 1 つ、決まった形のテキストに書く。先頭の行は描画先の大きさと倍率で、続く行は `t=<前の行からの時間 µs> pointer Down x=<画素> y=<画素> button=Left buttons=Left mods=Control kind=Mouse` の形（イベントの種類のあとに、キーと値の組。値は列挙の名前と不変カルチャの数で、数は往復で同じ値に戻る形 `R`）。先頭の行は `hyperplot-input 1 width=<幅> height=<高さ> scale=<倍率>`。記録は入力の経路で文字列を書くので確保する（フレームの経路ではない）。`InputReplay.Run(engine, TextReader, advance)`（`HyperPlot.Testing`）は、読み戻して同じ間隔で流す。記録の 1 つのイベントが 1 tick で、飛ばしたフレームの扱いは `InputScript` と同じ。大きさか倍率が記録と違えば `InvalidOperationException`。アプリの利用者の操作で起きた不具合を、ファイル 1 つで再現できる
- 行の形は §10 の I1a の行のテストが、書いて読み戻して同じ入力になることで確かめる

## 7. ホスト統合

### 7.1 ホストの契約

ホストは次を `PlotEngine` に渡す（要件 H-1）。

| 渡すもの | 内容 |
| --- | --- |
| 描画先 | バックエンドが描けるテクスチャ（共有テクスチャなど）と、その大きさ |
| 大きさと DPI | デバイスの画素の大きさ、DPI の倍率。変わったら通知する |
| 入力 | §6.1 のイベント |
| フレームの時機 | `PlotEngine.FrameRequested` を受けたら、ホストの描画の時機（WPF なら `CompositionTarget.Rendering`）に `RenderFrame` を呼ぶ。表示の tick を持つホストは、その tick の印を渡す（WPF なら `Dispatcher` ごとの `CompositionTarget.Rendering` の回の番号。§8.4、行 R3b4） |

**`PlotEngine`（行 I1a、Issue #266）**: 対話する描画の入口で、Core の `HyperPlot.Interaction` に置く。`HeadlessRenderer`（§7.5）は 1 回描いて読み出す道具として変えずに残し、`PlotEngine` は状態（仕様、ビュー、ツール）を持って、入力を受け、要るときだけ描く。中では同じ計画（`PlotPlan`・`FigurePlan`、§4.8）を使う。

- コンストラクタ: `IGpuBackend backend`、描画先の幅と高さ（物理画素）、`scale`（DIP から物理画素への倍率）、`PlotWorkerPool? pool`（null なら `Shared`）、`TimeProvider? time`（null なら `TimeProvider.System`）。描画先は `PlotEngine` がバックエンドで作って持ち、`Target`（`IRenderTarget`）で読める。ホストはそれを自分の表示へ写す（WPF は §7.2、行 W1a）。大きさと DPI の変化は下の `Resize`
- 仕様: `SetPlot(PlotSpec)`・`SetFigure(FigureSpec)`。検査は `HeadlessRenderer` の `Render` と同じで、コンパイルは次の `RenderFrame` で行う（検査は呼んだときに行い、例外はそこで投げる。図は図の検査（§4.5）を呼んだときに、各プロットの検査をフレームで行う）。ビューの扱いは §6.2 の「ビューと domain」
- フレーム: `event Action? FrameRequested` と `RenderFrame(TimeSpan? tick = null)`。`tick` は行 R3b4 の tick の印（§8.4 の「tick の始め方」）で、同じ値の呼び出しが 1 つの tick である。等しいかだけを比べ、時刻としては読まない。`RenderFrame` は、アニメーションを今の時刻へ進め（§6.2）、ビューを計画に渡して、変わった段だけをやり直し（§4.8 の「ビュー」）、描画先に描く。ツールの重ねて描くもの（§6.5）は、データと軸の後に描く。描いた後に読み出す口（`ReadPixels`）はテストと画像の出力のためで、`HeadlessRenderer` と同じ形
- **伸びる表（行 C4a、Issue #835 の決定 10）**: `bool DrawsAppendableTable`（描く仕様が追記できる表を使うか）と `bool CheckRows()`。ホストは、真の間だけ、画面の更新ごとに `CheckRows` を呼ぶ。最後のフレームより行が増えていれば `FrameRequested` を出し、フレームが求められているかを返す。プロットごとに数を 1 つ読むだけで、確保しない。追記したスレッドは、エンジンを呼ばない
- **tick を飛ばす（行 R3b4、Issue #677 の 2026-11-29 の決定。Issue #710 の 2026-12-05 の決定 4 で、飛ばすのを表示のホストに限った）**: tick の印を渡した `RenderFrame`（§8.4 の「tick の始め方」）は、描く前に、その tick の決めに従い、終わっていないいちばん外のフレーム（バックエンドの `FramesInFlight`、§5.2）が 2 つ以上なら、その tick を描かずに戻る。GPU が詰まったときに、ドライバが `Flush` の中で UI のスレッドを待たせる所まで CPU が進まないためである（§5.3 の「GPU の先行」、不変条件 7）。決めは tick の物（§8.4）が持ち、同じバックエンドを使うエンジンで tick ごとに 1 つにする。エンジンごとに決めると、後に描くエンジンが、同じ tick に先のエンジンが閉じたフレームを数えて飛ぶ。試作では、2 つのエンジンの後のほうが描けなくなった（600 tick 中 125 tick。Issue #677 の Result）。まだ 1 度もフレームを描いていないエンジンは、決めが飛ばすでも描く（PR #705 のオーナーの決定、2026-12-05。Issue #686 の決定）。描くまでエンジンはプロットのレイアウトを持たず、`Describe`・`HitTest`・ビューの操作が `InvalidOperationException` を投げるので、最初の `RenderFrame` の後にそれらを使うホストやアプリが、GPU が詰まっているときだけ例外に当たる。WPF のテスト（`AccessibilityTests.Peer_IsAnImageNamedByTheSummary`）が CI でそうなった。そのエンジンも tick には入り（番号を持つ）、tick の決めは変えない。1 つの tick に新しいエンジンが k 個あれば、終わっていないフレームは、飛ばす決めの 2 から、多くて k 個（各エンジンの描画先を作るフレームを入れて 2k 個）増える（数と UI のスレッドの待ちは §9 の「GPU の先行」）
  - **誰が読むか**: tick に印を渡して最初に入ったエンジンが `FramesInFlight` を読んで決め、後から同じ印で入るエンジンは、読まずにその決めに従う（§8.4 の「飛ばすもの」）。数が 1 以上なら、`FramesInFlight` はデバイスの喪失も読み、失っていれば `GpuDeviceLostException` を投げる。決めは数を読み終えてから置くので、投げても決めは置かれず、次に入るエンジンが読み直す。喪失で数は 0 になっているので描き、`BeginFrame` がデバイスを作り直す（§5.2。読みが投げることは PR #705（17eb152）が入れる）。仕様のないエンジン（何も描かずに戻る `RenderFrame`）は tick に入らず、ほかのエンジンの決めを変えない。マウスだけのフレーム（§5.4）は、キャッシュのフレームに入らないが、写しと重ねるものを GPU に送るので、tick と決めに入る
  - **印のない `RenderFrame`**: 印を渡さない `RenderFrame` は、tick には §8.4 の「tick の始め方」の規則で入る（呼ばれる順で見分け、今の tick にもう入っていれば、印があっても新しい tick を始める）が、飛ばさず、決めも `FramesInFlight` も読まない。表示の tick を持たない使い手（入力の台本 `InputScript`、ベンチの場面、自前のループで印を渡さないアプリ）は、呼んだら必ず描き、GPU が詰まれば、今までどおりフレームを閉じるときの `Flush` の中で待つ（§5.3 の「残る待ち」、不変条件 7 の例外）。同じ入力から同じ画素が出る（不変条件 11）。表示の tick を持つホスト（WPF、§7.2。後の XylemUI と Avalonia、表示の周期で回すアプリの自前のループ）は、その tick の印を渡す
  - **キャッシュのフレームとの関係**: 飛ばした tick は、キャッシュのフレーム（§5.5.2 の「キャッシュを分け合う計画」）を進めない。キャッシュのフレームは、飛ばさない tick で最初の計画のフレームが始まるときに進む（§8.4 の「計画のフレーム」）。飛ばした tick がキャッシュのフレームを進めると、描いた tick に求めた読みは、次の進みで、飛ばした tick に求められなかったものとして取り下げられ、読み終えたページも送らずに捨てられる（§5.5.2 の「読みの場所」）。GPU が詰まって 1 tick おきに飛ぶ間、ページが届かず、暫定のままになる。また、計画がキャッシュのフレームに入るのは記録の中で、決めはその前、エンジンが何かを送る前に要る
  - **tick のずれ**: tick の印を渡すホストでは、印が違えば新しい tick なので、ずれはない。ある tick に描かなかったエンジン（求めのなかったエンジン、見えなくなっていたビュー）が次の tick に最初に呼ばれても、新しい印の tick を始め、数を読み直して決める。行 R3b2 の Issue #677 の形では、呼ばれる順で見分けたので、前の tick の決めに加わり、1 tick 前の数で決めた決めに従った（PR #705 のレビューの問い 1）。印のない `RenderFrame` は飛ばさないので、古い決めに従うことはない
  - **飛ばした tick**: 記録も描画もせず、バックエンドのフレームも開かない（GPU に何も送らない）。アニメーションも進めない（次に描く tick が、その時刻まで進める、§6.2）。描き直しの求めは開いたまま、`FrameRequested` をもう一度出す（暫定のフレームが次のフレームを求めるのと同じ。求めのたびに tick をつなぐホストが、次の tick にまた呼ぶため）。tick の印を渡すホストは、求めを受けても、次の `RenderFrame` を表示の周期の次の tick まで待って、次の印で呼ぶ（WPF は `CompositionTarget.Rendering` で呼ぶので、この形になっている）。求めを受けてすぐに呼ぶと、GPU が詰まっている間、飛ばす `RenderFrame` を間隔なしに回し、CPU と電力を使う。後のホスト（XylemUI、Avalonia）とアプリの自前のループも、この取り決めに従う（PR #684 のレビュー）。`IsProvisional` は最後に描いたフレームのままで、`ProvisionalChanged` は出ない。マウスだけのフレームのために残したプロット（§5.4）も、ホバーのヒットも変えない。飛ばした間に置いたビューと仕様は、次に描く tick が描く。読み取り専用の `bool LastFrameSkipped` は、最後の `RenderFrame` が tick を飛ばしたときに真、描いたとき（と仕様がなく何もしなかったとき）に偽である。外のフレームでエンジンのフレームを包むホスト（WPF、§7.2）は、これを見て写しを送らない。飛ばす決めの道は確保しない（不変条件 3）
  - **2 つの理由**: 2 は Issue #677 の決定である（試作の (c)）。1 では、GPU が前のフレームを終えてから次のフレームが届くまでに隙間ができ、1 つのエンジンでは描く数が半分に落ちた。2 では、遅れの p50 / p95 が、2 つのエンジンで 32.4〜33.4 / 50.2〜51.5 ms、1 つで 30.6〜31.9 / 40.1〜42.0 ms になり（今の形は 885〜901 / 909〜926 ms と 1,192〜1,225 / 1,228〜1,260 ms）、描く数は今より 5〜7 % 少なく、UI のスレッドは待たなかった（tick の CPU 時間の p50 0.5〜0.9 ms）。確保はどの形も 0 B だった。GPU が詰まらない場面では、遅れ・描く数・待ちは今と同じで、GPU のフレームの時間はどの形でも変わらない（Issue #677 の Result）
  - **GPU 時間**: 飛ばした tick は GPU に何も送らないので、`LastFrameTime` は最後に測った描いたフレームのままで、飛ばした tick の時間は入らない。WPF の外のフレームは番号を持つ（§5.2）ので、`LastFrameTime` の番号は飛ばした分だけ飛ぶ。`LastFrameTime` を読むアプリも、ライブラリが GPU のクロックを追う比（§5.5.2 の「クロックを追う比」、行 R3b5）も、描いたフレームの時間だけを読む。tick の時間の和（§5.5.2）は予測の時間で決め、飛ばした tick には決めがない（計画がキャッシュのフレームに入らない）
- **大きさと倍率（行 W1a、Issue #282）**: `Resize(int width, int height, float scale)`（倍率はコンストラクタ・`Scale`・`HeadlessRenderer` と同じ `float`。`double` で受けると、同じ値を渡しても `Scale` と比べて違うことがある。PR #283 のレビュー）。値の検査はコンストラクタと同じ（`ArgumentOutOfRangeException`）。描画先は大きさが変わったときだけ作り直し、配置は次の `RenderFrame` でやり直す（倍率はテーマの長さに掛かるので、倍率が変われば配置とガイドの段から）。ビュー・アニメーション・履歴は残し、フレームを 1 回要求する。同じ値なら何もしない。`HeadlessRenderer` の倍率は作った後に変えないまま（§7.5）。計画（`PlotPlan`・`FigurePlan`）は描画先の大きさと倍率を受け取り直し、図のセルを置き直したときと同じく、配置と記録をやり直す。ピラミッドは持ったまま。層の M4 の出力の場所は描画先の長い辺で大きさが決まるので、それを超える大きさになったときだけ層の計画を作り直す（ピラミッドは保管庫から引き直す）。そのとき長い辺を 2 の冪に切り上げた分の場所を取り、ウィンドウを広げる間に画素ごとに作り直さない（行 W1a の実装、Issue #286）
- **機械の速さの倍率（行 R3b2、Issue #632。行 R3b4、Issue #710 の 2026-12-05 の 2 回目の決定 2 でバックエンドに移した）**: `PlotEngine` は倍率を持たない。倍率は、バックエンドの tick の物の `GpuTimeScale`（`IGpuBackend.Tick.GpuTimeScale`、既定 1.0 = 参照機。§5.2、§8.4 の「倍率」）に 1 つ置き、同じバックエンドの全部のエンジンとレンダラーが読む。`Auto` の点の層は、GPU 時間の予測 $\hat{T}$ にこれを掛けてから境目と戻りの帯と比べる（§5.5.2 の「ほかの機械」）。実行中に置いてよい。行 R3b2 では、アプリが実際のフレーム時間（バックエンドの `IGpuBackend.LastFrameTime`、§5.2。これもバックエンドに 1 つ）を見て後から合わせるためとした。行 R3b5 から、同じ機械の中の GPU のクロックの変化は、ライブラリが生の点のフレームの測った GPU 時間で比を追い、その比を利用者の値に掛ける（§5.5.2 の「クロックを追う比」、Issue #759 の決定 4・9）。利用者の `GpuTimeScale` は、P0 での参照機との機械の速さの違いで、フレームごとの時間から合わせるものではない。測った時間にはクロックの分が入っているので、そこから合わせると、クロックの分を追う比と二重に数える（Issue #759 の決定 15）。利用者の値が違えば（追う比の変化は数えない。決定 11）、エンジンは次の `RenderFrame` で、マウスだけのフレームのために残したプロット（§5.4）を使わずに記録し直し、覚えた描き方を新しい $\hat{T}$ と帯で判定し直す。値を置いてもエンジンはフレームを求めない（tick の物はエンジンを知らない）ので、アプリは置いた後に描き直したいエンジンを描く。WPF のビューの `GpuTimeScale` は、置くとそのビューのエンジンがフレームを 1 回求める（§7.2）
- 入力: `OnPointer`・`OnWheel`・`OnKey`・`OnGesture`（§6.1）。構成: `Views`（§6.2）、`Bindings`（§6.5）、`Constraints`（§6.2）、`Options`（§6.5）、`HitArea`（§6.3）、`HitTest`（§6.3、行 I2a）、`Hover`・`HoverChanged`（§6.5、行 I2b）、`Selection`・`SelectionChanged`・`Select`・`ClearSelection`・`SelectedRowsAsync`（§6.4、行 I3a）、`Links`（§6.4、行 I3b）、`Annotation`・`AnnotationChanged`（§6.5、行 I4a）、`Measurement`・`MeasurementChanged`・`Measure`・`ClearMeasurement`・`Statistics`（§6.5、行 I4b）、`CurrentView`、`ViewChanged`、`StartRecording`・`StopRecording`（§6.6）
- スレッド: 作ったスレッドだけから呼ぶ。ほかのスレッドからは `InvalidOperationException`（§6.1）
- 待ち方: 行 I1a の `RenderFrame` は、ヘッドレスと同じく、使う索引とワーカーの仕事が列の今の世代でそろうのを待ってから描いた（§4.8 の「ヘッドレスの待ち方」）。行 W1b1 から、フレームの中では待たない（§4.8 の「`PlotEngine` の待たない描き方」）。行 W1b2 から、層を作る段（Stat、数の x の積み上げ、分けた系列の集め、ファセット）もフレームの外で作る。行 W1b3 から、ラスタのミップマップの更新も待たない（§3.7 の「更新の進め方」）
- **暫定と失敗（行 W1b1、Issue #282・#291）**: `bool IsProvisional`（最後に描いたフレームが暫定か）と `event Action? ProvisionalChanged`。ワーカーの失敗は `event WorkFailedHandler? WorkFailed` で、`delegate void WorkFailedHandler(in WorkFailure failure)`、`WorkFailure` は `Plot`（プロットの番号。1 枚の図は 0、図はそのプロットの番号）・`Layer`（仕様の層の番号）・`Exception`（仕事が投げたまま）を持つ読み取り専用の構造体（`ViewChange` と同じ形）。出す時と作り直しは §4.8。`RenderFrame` は、層の仕事の失敗では投げない
- **要約（行 W1c、Issue #282、要件 N-10）**: `string Describe()` は、今の仕様と今のビューの英語の要約を返す。中身は、プロットの種類（層の Geom の並び）、タイトル、各軸のタイトルと今のビューの範囲（値はその軸の目盛りのラベルと同じ書式）、系列のラベルと Geom で、図ではプロットごとに並べ、ファセットのプロットはパネルの数を書く。フレームの経路の外で、呼ばれたときに作る（確保する）。まだフレームを描いていなければ `InvalidOperationException`（ビューの操作の API と同じ）
  - **軸の書き方（行 W1c、Issue #323 の決定 3）**: 数の軸は今のビューの両端を、その軸の目盛りのラベルと同じ書式で書く（行 W1c の実装: 固定の小数か指数の形、利用者の `NumericFormat` も同じ。小数の数は目盛りのラベルのものを使い、端の値がそれで表せないときは 3 桁まで増やす。目盛りが整数の [−1.5, 2.5] を「-2 to 2」と書くと範囲を偽るため。log と symlog の軸は、目盛りのラベルと同じく値ごとの桁で、端は有効数字 3 桁。time の軸は、目盛りのうち最も細かい区切りの書式）。カテゴリの軸は、最初と最後の見えるカテゴリ名と、見えるカテゴリの数を書く。polar は角と半径の軸として書く。flip のときも、画面の横と縦でなく x と y の名前で書く
  - **描かない層（決定 4）**: 失敗した層（`WorkFailed`）と、作っている途中の層は、系列の並びに残し、「not drawn」と添える。全部の層を作っている間（行 W1b2 の全部の層を作る仕事。背景とタイトルだけのフレーム）は、軸を書かず、層をすべて「not drawn」とする（Issue #327 の決定 3）
  - **暫定（決定 2）**: 最後に描いたフレームが暫定（`IsProvisional`）なら、要約の終わりに「(provisional)」と書く
- `Dispose`: 描画先と計画（ピラミッド）を解放する。`backend`・`pool`・表の列は持ち主が解放する（`HeadlessRenderer` と同じ）

### 7.2 WPF

`HyperPlot.Wpf` の `HyperPlotView` は、`PlotEngine`（§7.1）を WPF に置くコントロールである（要件 H-2・H-3）。行 W1a でホストの土台を作り、行 W1b1・W1b2 で暫定の表示（§4.8）、行 W1c でアクセシビリティの要約を足す（Issue #282）。暫定のフレームは `FrameRequested` で続けて来るので、ビューは W1a の形のまま描き続ける（行 W1b1）。

- **方式**: D3D11 で共有テクスチャ（`B8G8R8A8_UNORM`、`D3D11_RESOURCE_MISC_SHARED`）に写し、その共有ハンドルから D3D9Ex のテクスチャを開いて `D3DImage.SetBackBuffer` に渡す。WPF の要素をプロットの上に重ねられる（要件 H-2）。子の HWND（`HwndHost`）は WPF の要素を上に重ねられないので採らない
- **写し**: `PlotEngine` は自分の描画先（`Target`、§7.1）に描き、`HyperPlot.Rendering.D3D11` の公開の型 `D3D11SharedSurface` が、それを `CopyResource` で共有テクスチャへ写す。D3D9Ex の部分（デバイス、共有ハンドルから開いたテクスチャ、`D3DImage`）は `HyperPlot.Wpf` が持つ。Core の契約（`IGpuBackend`・`IRenderTarget`）は変えない（要件 N-6。共有テクスチャに直接描く案は `design-decisions.md`）。写す時間は行 W1a で測る（§9）
  - `D3D11SharedSurface` は、`D3D11Backend` と大きさから作り、共有テクスチャ 2 枚と、それぞれのイベントのクエリを持つ。`Present(IRenderTarget source)` は、`D3DImage` に渡していない方へ写してクエリを置き、`Flush` する（渡した方が 1 枚あればもう 1 枚、まだどちらも渡していなければ古い方。`D3DImage` が表示している方に写すと、WPF の合成の途中で中身が変わる。PR #283 のレビュー）。`source` が同じバックエンドの、同じ大きさの描画先でなければ `ArgumentException`。`TryTakeCompleted(out nint sharedHandle)` は、クエリの終わった最新の方（を `D3DImage` に渡した方とする）の共有ハンドルを、GPU を待たずに（`GetData` を `D3D11_ASYNC_GETDATA_DONOTFLUSH` で）返し、終わった方がなければ偽を返す。大きさが変わったら作り直す。`Present` はバックエンドのフレームを開くか、呼んだ側のフレームに加わる。写しの型は、描画先と同じく、デバイスの喪失でバックエンドが解放し、次のフレームで作り直す。作り直すと共有ハンドルが変わるので、ビューは新しいハンドルを開き直す（行 W1a の実装、Issue #286）
- **同期**: 写した後、完了した方を `D3DImage` に渡す（`Lock`、変わったときだけ `SetBackBuffer`、`AddDirtyRect`、`Unlock`）。完了した方がなければ前の方を表示したまま、次の `CompositionTarget.Rendering` でまた調べる。UI のスレッドは GPU を待たない（不変条件 7）
- **アダプタ**: 共有テクスチャは、同じアダプタの D3D11 と D3D9Ex の間でしか開けない（行 W1 の試し、Issue #282: 手元の GPU の D3D9Ex で、WARP の D3D11 の共有テクスチャを開くと `E_INVALIDARG`。GPU のない CI の runner では、D3D9Ex も D3D11 も Microsoft Basic Render Driver の上にあり、HARDWARE でも WARP でも開けて画素が一致した）。そこで `D3D11Backend.Create` に、アダプタの LUID を受ける省略できる引数 `long? adapterLuid` を足し、作ったデバイスのアダプタを `AdapterLuid` で読めるようにする。そのアダプタで作れなければ（ない LUID を含む）WARP に落ち、`AdapterLuid` がそれを示す。`HyperPlotView` は、D3D9Ex のアダプタ 0 の LUID（`IDirect3D9Ex::GetAdapterLUID(0)`）でバックエンドを作り、D3D9Ex のデバイスも同じアダプタに作る（「WPF and Direct3D9 Interoperation」の通りに、ウィンドウモードの 1 × 1 の裏のバッファと `D3DCREATE_MULTITHREADED`・`D3DCREATE_FPU_PRESERVE`。デバイスは表示しないので、`CreateDeviceEx` が求める HWND には、ページのダミーのウィンドウの代わりにデスクトップのウィンドウ（`GetDesktopWindow`）を渡す。PR #288 のレビュー）。バックエンドのアダプタが合わない場合（そのアダプタで作れず WARP に落ちた、アプリが別の GPU のバックエンドを渡した）は、読み出しの経路（下）で表示する。同じページは、WPF がサーフェスをアダプタの間で動かしうること、別の GPU につながるモニタに表示すると遅くなること、移った先のアダプタにサーフェスを作り直せば戻ることを書いている。v1 は作り直さず、アダプタ 0 のまま（別の GPU のモニタでは遅くなる）
- **バックエンドの持ち主**: `HyperPlot.Wpf` が、UI のスレッド（`Dispatcher`）ごとにバックエンドを 1 つ作り、そのスレッドのすべての `HyperPlotView` で共有する（バックエンドは 1 スレッド用、§5.2）。最初の `HyperPlotView` を作るときに遅れて作り、`Dispatcher.ShutdownStarted` で解放する。アプリが自分のバックエンドを使うときは、コンストラクタ `HyperPlotView(D3D11Backend backend)` で渡す（解放はアプリ）。D3D9Ex のデバイスも `Dispatcher` ごとに 1 つである
- **読み出しの経路（要件 H-3）**: WPF がソフトウェア描画のとき（`D3DImage.IsFrontBufferAvailable` が偽、D3D9Ex のデバイスが作れない）とアダプタが合わないとき、D3D11 で描いた結果を読み出して `WriteableBitmap`（`Pbgra32`）に写す。`HyperPlot.Rendering.D3D11` の公開の型 `D3D11ReadbackSurface` が staging のテクスチャを 2 枚持ち、`Present(IRenderTarget source)` で空いた方へ写し、`Present` は古い方（最後に写した方でない方）へ写す。`TryRead(Span<byte> destination, int stride)` で写し終わった最新の方を `D3D11_MAP_FLAG_DO_NOT_WAIT` で `Map` する（`DXGI_ERROR_WAS_STILL_DRAWING` なら偽を返し、前の画素のまま）。新しい方がまだ写し中で古い方を読んだときは、`HasUnread`（最後に写した方をまだ読んでいない）が真のままで、ビューは次の tick でまた読み、最後に描いたフレームを表示する（読めたら待つのをやめると、パンの最後のフレームが表示されずに残る。PR #288 のレビューの直しのテストで見つけた）。共有テクスチャの道も同じで、`D3D11SharedSurface.HasUnread`（最後に写した方をまだ渡していない）が真の間は受け取りを続ける。ただし、その間に次のフレームが要求されたら待つのをやめ、次の tick で描く（行 W1b1 の実装。暫定のフレームが続けて来ると、新しい方の写しが終わる前に古い方を受け取り、最後のフレームが表示されなかった。WPF のテストで見つけた）。UI のスレッドは GPU を待たず（不変条件 7）、表示は 1 フレーム遅れる（待って読む案は `design-decisions.md`）。`IsFrontBufferAvailableChanged` で真に戻ったら、D3D9Ex の資源を作り直し、`SetBackBuffer` を呼び直して共有へ戻る（`SetBackBuffer` は `enableSoftwareFallback` なしの形で、フロントバッファがない間 WPF は裏のバッファを放す。同じページ）。フロントバッファがない間は、`SetBackBuffer` に null を渡さない。null を渡すと WPF は `D3DImage` をそれまでのビットマップから切り離し、切り離したビットマップは通知を出さず、null では新しいビットマップも作られないので、`IsFrontBufferAvailable` が真に戻らず、ビューは読み出しの経路のままになる（dotnet/wpf の main の `D3DImage.SetBackBuffer`、`CInteropDeviceBitmap::Detach`、`CInteropDeviceBitmap::NotifyAdapterStatusInternal`。2026-11-21 に読んだ）。その間 `HyperPlotView` は、表示していた共有テクスチャを忘れ、自分が開いた D3D9Ex の面だけを放す。Issue #556 の計測（2026-11-21、.NET 10、Release。WPF の描画モードをソフトウェアにして戻す喪失 12 件と、試験の中の喪失 15 件）では、null を渡す形は 11 件の喪失のうち 0 件が真に戻り、渡さない形は 16 件のうち 15 件が真に戻った（残りの 1 件は、喪失の 12 ms 後にビューが破棄された）。却下した形（一定の間隔で渡し直す、ソフトウェアのフォールバック）は `design-decisions.md`
- **デバイスの喪失**: `RenderFrame` が `GpuDeviceLostException` を投げたら、`HyperPlotView` は写しの型と D3D9Ex のテクスチャを捨て、次のフレームを要求する。バックエンドは次のフレームでデバイスを作り直す（§5.2）。D3D9Ex のデバイスの喪失は、写す前に `CheckDeviceState` で調べ（D3D9Ex では `TestCooperativeLevel` は常に成功を返す。同じページ）、失っていたら `SetBackBuffer(null)`（フロントバッファがある間だけ。「読み出しの経路」の項）の後に D3D9Ex のデバイスと資源をすべて作り直して同じ形で戻る。作り直せない間（ドライバの入れ替えの最中など、`CreateDeviceEx` が両方の頂点処理で失敗する）は、そのフレームを描き直して読み出しの経路で表示し、フレームのたびに作り直しを試し、作れたら共有へ戻る。`PlotEngine.Resize`（大きさと DPI の変化）が `GpuDeviceLostException` を投げたときも、WPF の配置の中に出さずに同じ扱いにし（写しの型を捨て、次のフレームを要求する）、その大きさは次のフレームでデバイスを作り直した後に当てる。表示の道（共有か読み出しか）が、写しの表示を待つ間に変わったら、その写しを捨てて描き直す（PR #288 のレビュー）
- **DPI と大きさ**: `VisualTreeHelper.GetDpi` と `OnDpiChanged` で倍率を、`SizeChanged` で DIP の大きさを受け取り、物理画素の幅と高さ（DIP × 倍率を四捨五入）と倍率（WPF の `DpiScale` の `double` を `float` に直す）で `PlotEngine.Resize` を呼ぶ（§7.1）。写しの型も作り直す。幅か高さが 0 の間と、見えない間（`IsVisible` が偽。たたんでも WPF は大きさの変化を知らせない）は描かず、フレームが欲しくても `CompositionTarget.Rendering` から外す。大きさが戻るか見えるようになったら（`IsVisibleChanged`）、同じ大きさでも（`Resize` が何も要求しなくても）欲しかったフレームを描く（PR #288 のレビュー）
- **伸びる表（行 C4a）**: `Engine.DrawsAppendableTable` が真の間は、描くものがなくても `CompositionTarget.Rendering` につないだままにし、回ごとに `CheckRows` を呼ぶ。行が増えていれば、同じ回で描く。偽なら、この確認も、つないだままにすることもない
- **フレームの時機**: `FrameRequested` を受けたら、`CompositionTarget.Rendering` につなぐ。呼ばれたら `RenderFrame` を呼び（行 R3b4 から、`Dispatcher` ごとの `Rendering` の回の番号を tick の印として渡す。番号は `HostResources` が数え、同じ回のビューは同じ番号を渡して 1 つの tick に入る。§8.4 の「tick の始め方」、Issue #747 の 2026-12-05 の決定）、写して `D3DImage`（か `WriteableBitmap`）に渡す。`RenderFrame` と写しは、バックエンドの 1 つのフレームの中で行う（`LastFrameTime` が両方の GPU 時間になる）。描くフレームも渡す写しもない呼び出しで外す。フレームが続く間（パン、アニメーション、行 W1b1・W1b2 の暫定）はつないだままにし、最後のフレームの後に 1 回何もしない呼び出しがある。つなぐたびに WPF の処理の一覧を作り直して確保するので、毎フレームつなぎ直さない（行 W1a の実装、Issue #286）。完了した方がまだない写しを待つ間もつないだままにする。画面にないとき（`Unloaded`）はつながない。`Spec` が null のとき、大きさが 0 のとき、見えないときは、呼ばれたら外す。また仕様を置いたときもつなぎ直す（エンジンは `RenderFrame` までの要求を 1 回にまとめるので、null の前の要求が残っていると `FrameRequested` は来ない）（つないだままだと、WPF は何も描かないビューのために描画の tick を回し続ける。PR #288 のレビュー）
  - **飛ばした tick（行 R3b4、Issue #677 の 2026-11-29 の決定）**: `RenderFrame` が tick を飛ばしたら（`LastFrameSkipped`、§7.1 の「tick を飛ばす」）、ビューは写しを送らず（`Present` を呼ばない）、描いたフレームの数も要約の知らせ（行 W1c）も進めず、欲しいフレームを残して `CompositionTarget.Rendering` につないだままにする（エンジンは `FrameRequested` をもう一度出す）。外のフレームは、命令を送る口を呼ばずに閉じるので、何も送らない（§5.2）。写しの受け取り（`TryTakeCompleted`、`TryRead`）は、飛ばした tick も GPU を待たずに続ける。デバイスの喪失の後に残した大きさを `Resize` で当てる tick は、外のフレームの中で描画先を作るので、飛ばしても送りが残る（喪失の後は `FramesInFlight` が 0 なので、その tick はふつう飛ばない）。数えるのはいちばん外のフレームなので、`Flush` が 2 回あるこの道の 1 フレームも 1 と数える（§5.3 の「GPU の先行」）。同じ `Dispatcher` のビューは 1 つのバックエンドを共有し（上の「バックエンドの持ち主」）、同じ印を渡すので、同じ tick に描くビューは一緒に飛ぶ。決めは、その tick に最初に入ったビューのエンジンが `FramesInFlight` を読んで決め、後のビューは読まずに従う（§8.4 の「飛ばすもの」）。見えなくなっていたビューが戻った最初の tick も、新しい印の tick なので、前の tick の決めには従わない
- **ポインタが外へ出たとき（行 I2b、Issue #347 の決定 6）**: `MouseLeave` で `PointerEventKind.Leave` を渡し、エンジンはホバーを空にする。マウスだけのフレームも、上の「フレームの時機」の仕組みのまま描く
- **入力**: §6.1 の「WPF の変換」
- **名前の衝突（行 K1）**: 行 K1 の `HyperPlot.Rendering.Transform3D` は、WPF の `System.Windows.Media.Media3D.Transform3D` と同じ名前である。両方の名前空間を `using` するファイルでは、別名の using か完全な名前で書く。名前は変えない（§13.2 の「行 K1」、Issue #509 の決定 32）
- **API**: 依存関係プロパティ `Spec`（型は `SpecNode`、既定は null）が `PlotSpec` なら `SetPlot`、`FigureSpec` なら `SetFigure` を呼ぶ。ほかの `SpecNode` は `ArgumentException`（`Spec` を `Plot` と `Figure` の 2 つに分ける案は `design-decisions.md`）。null なら何も表示しない（画像を外す。行 W1a の実装、Issue #286）。ビューの操作・割り当ての表・制約・通知は、読み取り専用の `Engine`（`PlotEngine`）から使う。機械の速さの倍率 `GpuTimeScale`（§5.5.2 の「ほかの機械」、行 R3b2、Issue #632）は、ビューの読み書きのプロパティでもあり、行 R3b4 から、読むとビューのエンジンのバックエンドの値（`IGpuBackend.Tick.GpuTimeScale`、§8.4 の「倍率」）、置くとその値に置く（例外も同じ）。同じ `Dispatcher` のビューは 1 つのバックエンドを共有するので、1 つのビューで置いた値は、全部のビューに効く。違う値を置いたビューは、自分のエンジンのフレームを 1 回求める。ほかのビューは、次に描くときに新しい値を使う（Issue #710 の 2026-12-05 の 2 回目の決定 2、3 回目の決定 4 の (g)）。依存関係プロパティにはしない（Issue #710 の 2026-12-05 の 3 回目の決定 3。理由は Issue #632 で退けたときと同じで、WPF の値の検査は `ArgumentException` を投げ、エンジンの `ArgumentOutOfRangeException` と合わない）。`HyperPlotView` は `IDisposable` で、`Dispose` はエンジン（その描画先と計画）と写しの型を解放する。バックエンドはその持ち主が解放する。破棄したビューは、入力（マウス、ホイール、タッチ、Manipulation、キー、キャプチャの喪失、`WM_MOUSEHWHEEL`）、大きさと DPI の変化、`Spec` の変更、`GpuTimeScale` の変更（値の検査もしない。行 R3b2、Issue #632）を受けても何もしない。入力は処理済み（`Handled`）にしないので、親の要素に回る。`Dispose` は窓のフック（`WM_MOUSEHWHEEL`）を外し、ビューが持っていたマウスと指のキャプチャを放す。窓に残ったビューや、マウスが乗ったまま木から外したビューにも、WPF は入力を送り続けるからである。破棄したエンジンを呼ぶと `ObjectDisposedException` が WPF の入力の処理から出て、アプリでは処理されない例外になる（Issue #601 の決定、2026-11-22。キャプチャを放すことは実装の PR で足した）。`Dispatcher` が終わるときにはバックエンドが残りの資源を解放する（行 W1a の実装、Issue #286。エンジンはピラミッドを持つので、ビューを木から外したアプリが早く解放できるように）。`Engine` はコンストラクタで 1 × 1 の大きさで作り、配置のときに `Resize` する。`HyperPlotView` は `FrameworkElement` の派生で、中に `Image`（`D3DImage` か `WriteableBitmap`）を 1 つ持つ。XAML とコードの両方から使える
- **アクセシビリティ（行 W1c、要件 N-10）**: `HyperPlotView` の `AutomationPeer`（`FrameworkElementAutomationPeer` の派生、種類は `AutomationControlType.Image`）の `Name` は、アプリが `AutomationProperties.Name` を置いていればそれ、なければ `PlotEngine.Describe()`（§7.1）である。エンジンがまだフレームを描いていない間（`Describe` が投げる間）は、`Name` は空である（Issue #686 の実装で書いた、今の形）。仕様かビューが変わったら、聞き手がいるとき（`AutomationPeer.ListenerExists`）だけ `Name` の変化を知らせる。点ごとの読み上げは対象外（要件 N-10）
  - **知らせる時機（行 W1c、Issue #323 の決定 1・2）**: 仕様の変化は、その仕様を描いた最初のフレームの後に知らせる。置いた時点では、要約がまだ前のフレームのものだからである（Issue #327 の決定 4、PR #329 のレビュー）。`Spec` を null にしたときは、`Name` を空にして、すぐ 1 回知らせる。画面に何もないのに、前のプロットを語らないためである（PR #329 のレビュー）。ビューの変化（パン、ズーム、アニメーション）は、動きが止まってから 1 回だけ知らせる。止まったとみなすのは、最後の変化から 500 ms で、エンジンの `TimeProvider` で測る。毎フレーム知らせると、スクリーンリーダーが読み上げを始め直し続けるためである。暫定でなくなったとき（`ProvisionalChanged`）も、もう一度知らせる
    - 検知の形: ビューが止まるとフレームの要求も止まり、ビューは `CompositionTarget.Rendering` から外れる（上の「フレームの時機」）。そのため、次の tick では見られない。ビューは、ビューの変化のたびに、エンジンの `TimeProvider` の 500 ms のタイマー（`CreateTimer`）を掛け直す。タイマーは 1 本だけ持つ
    - タイマーはスレッドプールで鳴るので、鳴ったら `Dispatcher` に戻してから、聞き手がいれば `Name` の変化を 1 回知らせる。ビューが外されたとき（`Unloaded`）と捨てられたとき（`Dispose`）は、タイマーも捨てる（`Engine` は読み取り専用で、差し替えはない。PR #324 のレビュー）
    - 暫定でなくなったときの知らせも、同じ 500 ms の規則に従い、タイマーを掛け直す。パンの最中にピラミッドができても、読み上げを始め直さないためである（PR #324 のレビュー）
    - テストは、偽の `TimeProvider` の時刻を進めてタイマーを鳴らす。その時刻の前に描いたフレームでは知らせないことと、鳴った後に 1 回だけ知らせることを見る
- **サンプル**: `samples/WpfPlot` は、1 つのウィンドウにタブを 3 つ置く。時系列の 2 本の線（点の数は既定で 1e7、引数 `--points` で 1e8・1e9。プロットの上に WPF のボタンを重ねる、要件 H-2）、ファセット、図（`FigureSpec`）。時系列のピラミッドを作る間は、`ProvisionalChanged` でウィンドウのタイトルの終わりに「(provisional)」を出す（ホストの通知の例、行 W1b1）。JIT で動かす（下の AOT）
- **テスト**（`tests/HyperPlot.Wpf.Tests`、Windows だけ）: WPF の `Dispatcher` は、テストのアセンブリの専用のスレッド 1 本で扱う（`.cursor/rules/testing.mdc`）。入力の変換とキャプチャ、DPI と大きさの変化、`Spec`、読み出しの経路の画素（ヘッドレスの描画と比べる）、D3DImage の道を確かめる。D3D9Ex と D3DImage の道は、GPU のない CI の runner でも Basic Render Driver の上で走るので（上の「アダプタ」）、スキップしない。共有テクスチャへの写しと完了の判定は、`tests/HyperPlot.Rendering.D3D11.Tests` で、D3D9Ex のアダプタ 0 に作ったバックエンドで確かめる（手元の GPU の D3D9Ex は WARP の共有テクスチャを開けない。CI ではアダプタ 0 が Basic Render Driver。行 W1a の実装、Issue #286）。読み出しの型は WARP で確かめる。入力の変換は、`HyperPlotView` の中の値を受ける口（位置・ボタン・指の動き・キー・`WM_MOUSEHWHEEL` の値）で確かめる。WPF のマウスのイベントの位置はマウスの実際の位置から読まれ、テストで決められないため。項目は §10 の W1a の行
- **確保（不変条件 3 の例外、オーナーの決定 2026-11-07、Issue #286）**: HyperPlot のコード（エンジンの描画、写し、受け取り、読み出し）は温まった後に確保しない（WPF のない STA のスレッドの Zero-Alloc テスト）。WPF の API は中で確保し、1 フレームに `D3DImage.Lock` が 32 B、`D3DImage.SetBackBuffer` が約 40 B（2 枚を交互に渡すので受け取るたびに呼ぶ）、読み出しの経路では `WriteableBitmap.Lock` が 42 B。WPF のスレッドでは、エンジンが待つ間に WPF の処理が走り、その確保もこのスレッドに数えられる（20 フレームで 0〜350 B。同じエンジンを WPF のない STA のスレッドで回すと 0 B）。これらは WPF の中の確保で、例外とする（計測は `docs/benchmarks/w1a-wpf.md`）
- **AOT**: WPF は NativeAOT に対応しないので、このプロジェクトは `IsAotCompatible=false`。自身のコードはリフレクションを使わず、Core とバックエンドの AOT の検査は WPF のないサンプルで行う

### 7.3 XylemUI

後の行で設計する。案は、XylemUI の D3D11 のデバイスを共有し、HyperPlot の描いたテクスチャを XylemUI の DisplayList の要素として合成すること。XylemUI 側に「外部のテクスチャを描く要素」が要るので、XylemUI のロードマップと合わせて決める。

### 7.4 Avalonia

後の行で設計する。Windows では Avalonia の GPU の相互運用（共有ハンドルの取り込み）を使う案、macOS / Linux では Metal / wgpu のバックエンドとの組み合わせになる。

### 7.5 ヘッドレス

`HeadlessRenderer`（Core の `HyperPlot.Rendering`、§5.2）は、バックエンドのオフスクリーンの描画先に描き、readback して PNG にする（要件 R-8）。テスト（§10）、画像の出力、NativeAOT の検査のサンプル（`samples/HelloPlot`）がこれを使う。描いた画像を基準と比べるのは `HyperPlot.Testing` の `GoldenImage`（§10.1）である。使うのは GPU の契約（`IGpuBackend`・`IRenderTarget`）と BCL だけなので、Metal / wgpu のバックエンドを足すときに書き直さない（要件 N-6、オーナーの決定 2026-10-28）。バックエンドに固有の readback（D3D11 の staging と `RowPitch`）は、そのバックエンドの描画先の側にある（§5.3）。

- 幅と高さは物理画素で、画面の大きさと別に決める。範囲は `RenderTargetDescription`（§5.2）と同じ
- `Render(RenderList list)`（行 R2）は、フレームを開始し、`IGpuBackend.Draw` で描画先に描いて終える。`Clear` と組み合わせて、背景を塗ってから線を描く
- `Render(PlotSpec plot)`（行 G1）は、仕様をコンパイルし（§4.8）、索引ができるのを待って、プロットを描画先の全体に描く。行 G3 からは、描画先をテーマの背景で塗り、ガイドを配置して、パネルにデータを、まわりに軸・タイトル・凡例を描く（§4.6）。コンパイルの結果は最後に描いた仕様の分を持ち、次の仕様とは差分でやり直す（§4.8）。ピラミッドを作るプールは、コンストラクタの省略できる引数 `pool` で渡し、渡さなければ `PlotWorkerPool.Shared` を使う。`plot` が null なら `ArgumentNullException`、検査と学習の例外は §4.8・§4.2 のとおり。ピラミッドか X の統計の失敗は、その例外を包まずに投げ直す（§4.8 のヘッドレスの待ち方）
- `Render(FigureSpec figure)`（行 G6c）は、図をコンパイルし（§4.8 の「図の計画」）、索引ができるのを待って、1 つのフレームの中で、描画先を図の `Theme.Background` で塗り、図のリスト（セルの背景とタイトル）と各プロットのリストを続けて描く（§4.6 の「図の配置」）。待ち方と失敗の扱いは `Render(PlotSpec)` と同じで、どれかのプロットが投げれば図は描かない。1 枚の図の計画と図の計画は別で、同じ `HeadlessRenderer` で `Render(PlotSpec)` と `Render(FigureSpec)` を切り替えると、使わなくなった方の計画を捨てる（差分はそれぞれの中だけ）
- **倍率（行 G3）**: コンストラクタの `scale` は DIP から物理画素への倍率（150 % なら 1.5）で、`Render(PlotSpec)` がテーマの長さと `LineLayerSpec.Style` に掛ける（§4.6）。有限で 0 より大きくなければ `ArgumentOutOfRangeException`。作った後に変えない。DPI の変化を受けて描き直す口は `PlotEngine.Resize`（行 W1a、§7.1）である。`Render(RenderList)` と `MeasureText` は物理画素のままで、倍率を掛けない
- **機械の速さの倍率（行 R3b2、Issue #632。行 R3b4 でバックエンドに移した）**: `HeadlessRenderer` は倍率を持たない。上の DIP の倍率とは別の、機械の速さの倍率は、バックエンドの tick の物の `GpuTimeScale`（§5.2、§8.4 の「倍率」）に 1 つ置き、`Auto` の点の層の GPU 時間の予測 $\hat{T}$ に掛けてから、境目と戻りの帯と比べる（§5.5.2 の「ほかの機械」）。点の数の上限と予算の条件には掛けない。行 R3b5 のクロックを追う比（§5.5.2 の「クロックを追う比」）は、`HeadlessRenderer` では待つ `Render` も含めて 1 として扱い、比を取らない（Issue #759 の決定 10。同じ入力から同じ画素が出るため、不変条件 11）。持っている計画（1 枚の図の計画か図の計画と、その全部のプロットの計画）は、決めのときにバックエンドの値を読む。値が違えば、次の `Render(PlotSpec)` と `Render(FigureSpec)` は、同じ仕様でも記録し直し、覚えた描き方を新しい値で判定し直す。同じ値は何もしない（Issue #710 の 2026-12-05 の 2 回目の決定 2）
- **GPU の先行（行 R3b4、Issue #677）**: `HeadlessRenderer` の `Render`（待つ `Render` を含む）は tick を飛ばさず、終わっていないフレームの数も待たない（§7.1 の「tick を飛ばす」は、tick の印を渡したエンジンだけのものである。§8.4 の「飛ばすもの」）。`Render` は印を持たず、tick には呼ばれる順で入る（§8.4 の「tick の始め方」）。`Render` から戻った後の `ReadPixels`・`WritePng`・`GoldenImage` の比較は、渡した仕様の画像を読むので、飛ばせない。数が減るのを待つ形は、Issue #677 で退けた (a) と同じく、ドライバが `Flush` の中で待つ時間を別の場所で待つだけである（`design-decisions.md`）。ヘッドレスは UI のスレッドではない（§4.8 の「ヘッドレスの待ち方」）ので、ドライバが `Flush` の中で待たせることは不変条件 7 に触れない。readback は GPU の完了を待つ（§5.3）ので、`ReadPixels` から戻ったときには、それより前のフレームはすべて終わっている。待つ `Render` の回は 1 つのいちばん外のフレームの中にあり、1 つの tick の中の段でもある（行 R3b4、§8.4 の「tick の中の段」）。1 回の `Render` は終わっていないフレームを 1 つ足す。同じバックエンドの、印を渡すエンジンは、このフレームも数える（§5.2）
- **暫定の印（行 R3b4、Issue #742 の 2026-12-05 の決定 2・7・8）**: `IsProvisional`（読み取り専用）は、最後の `Render` の結果で、待つ `Render` が最後の回の後に置いた暫定の印である（§5.5.2 の「ヘッドレス」の「待つ `Render` の印」）。`Render(FigureSpec)` の後は、図のどれか 1 つのプロットの計画で印が立っていれば真である。最初の `Render` の前は false で、例外を投げた `Render` の後は前の値を残し（`PointFraction` と同じ形）、`Render(RenderList)` と `Clear` では変えない（Issue #742 の決定 10）。イベントは作らない。読み終えたページは、次の `Render` が送って続ける
- **`SpecPlot`（行 G3）**: `samples/SpecPlot` は、`PlotSpec` で 2 系列（1e6 点、Unix 起点の ns で 2026 年 1 月 1 日から 1 ms ごとの `Column.UniformInteger` の X、シードつきの正弦波と雑音の `float` の Y、ラベル "ch1" と "ch2"）を、time の x 軸（タイトル "Time"）、nice の linear の y 軸（タイトル "Value"）、タイトル、凡例つきで、1,280 × 720 に `Theme.Light` と `Theme.Dark` の 2 枚の PNG に書く。NativeAOT の検査に `HelloPlot` と並べて使う（`.cursor/rules/aot.mdc`）。行 G4 から、3 枚目の PNG に、同じ時系列から作った band（移動の min と max の列）と step と bar と errorbar を描く。`HelloPlot` は変えない（ゴールデン画像の場面を共有している、§10.1）
- `MeasureText(string text, in TextStyle style)`（行 T1）は、`IGpuBackend.Text.Measure` を呼ぶ（バックエンドの `TextEngine` の整形のキャッシュを使う、§5.6）。描かないのでフレームを開かない。引数の検査は `RenderList.DrawText` と同じ（`position` を除く、§5.1）
- **`HelloPlot` の見出し（行 T1）**: `samples/HelloPlot` は、`HelloScene.Record` の後に `DrawText` で 1 行の見出し（点の数と系列の数）を足して描く。ゴールデン画像のテスト（§10.1）は `HelloScene` だけを描くので、DirectWrite の画素は基準に入らない（§10 の T1 の行）
- `Dispose` は自分の描画先と、コンパイルの結果（ピラミッド）を解放する。`backend` と `pool` と表の列は持ち主が解放する（`PlotWorkerPool.Shared` は解放しない）
- **PNG**: 自前で書く（§0 の表、`System.IO.Compression.ZLibStream`）。前乗算を戻した 8 ビットの RGBA（色の型 6）で、チャンクは `IHDR`・`sRGB`（rendering intent 0）・`gAMA`（45455）・`cHRM`（sRGB の白色点と原色）・`IDAT`・`IEND` の順。PNG の仕様（W3C の第 3 版 §11.3.2.5）は、`sRGB` を読まない読み手のために、`sRGB` を書く書き手に `gAMA` を（`cHRM` は任意で）併せて書くよう勧め、値を Table 17 に決めている（`gAMA` 45455、`cHRM` は白色点 31270 / 32900・赤 64000 / 33000・緑 30000 / 60000・青 15000 / 6000）。任意の `cHRM` も書くのは、§12.2 の勧め（`cHRM` を書くなら `gAMA` も）と合わせて、どの読み手にも同じ色を渡すためである。行のフィルタは 0（なし）。圧縮した出力は 64 KiB のバッファにため、埋まるごとに `IDAT` を 1 つ書く（PNG は `IDAT` をどこで切ってもよい）。確保は、画像 1 枚分の画素（幅 × 高さ × 4 バイト、最大 1 GiB）と、そのバッファと 1 行の分である。`IRenderTarget.ReadPixels` が画像全体を読む形なので、画素は 1 枚分を持つ（オーナーの判断、2026-10-28、`design-decisions.md`）。`stream` は巻き戻せなくてよい。CRC32 も自前で書く（`System.IO.Hashing.Crc32` は BCL ではなく NuGet のパッケージ）。`WritePng` はフレームの経路ではない。`stream` が null なら `ArgumentNullException`

## 8. スレッドとフレーム

### 8.1 スレッドのモデル

| スレッド | 仕事 |
| --- | --- |
| UI のスレッド | ホストの呼び出し、入力、仕様の差し替え、ヒットテスト、フレームの描画（v1）。WPF の `D3DImage` は UI のスレッドで更新する必要があるので、v1 は描画も UI のスレッドで行う |
| ワーカー（`PlotWorkerPool`、固定の数のスレッド） | O(N) の仕事: チャンクの統計、LOD、タイル索引、Stat、変換、選択のビット列。フレームの中の並列（系列ごとの M4）もここで行う。その入り口は行 S1 で足す |
| 層を作るタスク（行 W1b2、ピラミッドの保管庫ごとに 1 つ、.NET のスレッドプール） | エンジンの計画の層を作る計算（Stat の派生の表、数の x の積み上げ、分けた系列とファセットの集め）。ワーカーの仕事を待ってよい。M4 の一括抽出、ピラミッドの保管庫、計画の状態には触らず、作った結果だけを計画のスレッドに渡す（Issue #297）。ヘッドレスは使わない |

- ワーカーの結果は不変のスナップショットとして作り、版を付けて差し替える（参照の原子的な入れ替え）。フレームは始まりに最新の版を読む
- 例外はピラミッドのブロックで、作り直しのたびに確保と解放をしないよう、その場で書き換えて版の前後読み（seqlock）で確かめる（§3.3）
- 空間タイル索引（§3.4）は、作り直しのたびに写しを新しく作るので、スナップショットを差し替える。読む側は参照の数を足して借り、返すまで古い写しは解放されない
- UI のスレッドはワーカーの完了を待たない（不変条件 7）。間に合わなかった結果は次のフレームで使う
- フレームの中の並列は、事前に確保した仕事の構造体で fork-join する（アロケーションしない）。UI のスレッドは、この画素数で抑えた仕事の終わりだけを待つ（不変条件 7 の例外）。入り口は、フレームの経路で最初に M4 を呼ぶ行 S1 で足す（§5.5.1 の `M4Batch`）
- **fork-join の動き（行 S1）**: `PlotWorkerPool.Extract` は、バッチの系列を仕事として積み、ワーカーを起こし、呼び出し側のスレッドも仕事を取って進め、すべての仕事の終わりを待つ。ワーカーは、次の仕事を選ぶたびにフレームの仕事をピラミッドのチャンクや統計の先行計算より先に取る。全部のワーカーがチャンクを構築中でも、フレームは呼び出し側だけで終わるので、待つのは構築中のチャンク 1 つ分（2^20 要素の統計と水準 1 の 1 回の走査は、`float` で 762 µs。`docs/benchmarks/b1-data-layer.md`）までである
- **ワーカーへの見せ方**: プールは、進行中のバッチの連結リストの先頭をロックの中で持つ。各 `M4Batch` はリストの節（次への参照）を自分の中に 1 つ持ち、`Extract` の始めにリストにつなぎ、終わりに外す。今の `_works` の配列のように登録のたびに配列を作り直さないので、`Extract` は確保しない（確保はバッチを作るときの 1 度だけ）。終わったバッチの参照はプールに残らない。ワーカーの `RunOne` は、このリストを `_works` より先に見る。別のバッチの `Extract` は、別のスレッドから同時に呼べる
- **フレームの仕事の種類（行 K1c）**: リストの節は internal のインターフェイス `IFrameJobs`（次への参照、残りの有無、1 つ取って進める、終わりを待つ）で、`M4Batch` と、3D の長い線を記録する `LineJobs3D`（§13.2 の「行 K1」）が実装する。取る順も待ち方も同じである。`LineJobs3D` は 1 本ずつ `PlotWorkerPool.Run` で fork-join する
- **仕事の番号（`JobTickets`、行 K1c）**: 仕事の数と、次に取る番号は、64 ビットの 1 つの値で持つ。同じ物を何度も走らせるので、残りがあると見たワーカーが、その回が終わってから取りに来ることがある。2 つの値に分けると、遅れたワーカーが新しい数と古い番号を見て、次の回の仕事を始まる前に取り、その仕事が 2 回走りえた
- **索引の仕事（行 C3a）**: 空間タイル索引（§3.4）も、ピラミッドと同じ `PoolWork` としてプールに登録する。ワーカーが仕事を選ぶ順は、フレームの仕事、要求されたピラミッドのチャンク、残りの仕事（登録の順）で、索引の仕事は残りの仕事に入る（索引は要求の仕事を持たない）。ワーカーが索引の仕事を進めている間も、フレームは呼び出し側だけで終わる。ワーカーがフレームの仕事に加わるのは、手元の仕事を終えた後である。そのため走査の 1 つの単位（`RowsPerUnit` 行）を、1 チャンクのピラミッドの構築と同じ程度の時間に抑える。単位に分けない仕事（確保、カウンタの足し合わせ、表、公開）の時間は、行 C3a が段ごとに測る（§9）
- **カテゴリやセルの数の長さの部分に書く仕事**（Issue #798 の決定 1）: 行 G5a の積み上げの和、行 G5b の count・summary・bin、行 G7b のカテゴリごとの最小・最大、行 R3e1 のカテゴリの x の line と step のセルは、決まった数の部分を持ち、最後に合わせる（§5.5.3）。和を足す仕事は、チャンクを 8 以下の組（チャンクの続いた区間）に分け、組ごとに 1 つの部分を持ち、組の順に合わせる。足さない最小・最大と line・step のセルは、プールのワーカーの数以下の部分を持ち、部分の仕事が共有の番号からチャンクを 1 つずつ取る（Issue #798 の決定 4・7）。仕事は O(N + 部分の数 × セルの数) である。カテゴリの x の縦の rule の行の数も同じ形で数え、プールのワーカーの数 × カテゴリの数 × 8 B が 33,554,432 B（32 MiB）を超えたら、部分を作らずに共有の並びへ不可分に足す（O(N + カテゴリの数)。§5.5.3、Issue #798 の決定 12・15・16）。チャンクごとに部分を作ると O(チャンクの数 × セルの数) になり、O(N) でなくなる（1e9 行・1e6 カテゴリのセルの仕事で 45.9 秒、`design-decisions.md`）。1 つの組や部分は 1 つの仕事の単位で、ピラミッドの 1 チャンクより長い。その間もフレームは呼び出し側だけで終わる（上の「fork-join の動き」）
- **ページの読み出しの仕事（行 R3b2）**: 生の点のページの読み出し（§5.5.2 の「行 R3b2 の重なりと予算」）は、キャッシュがプールごとに 1 度登録する専用の `PoolWork` で、「要求された仕事」としてワーカーに取られる。1 つの仕事は 1 ページの読みで、同時に読むのは、並べ替えの元の 10 枚の分の 10 個までである（求めた読みと読み終えた読みは、全部の点のページ 10 枚分のバイトまで。Issue #682）。1 ページの読みは、試作でページキャッシュにある写しが 0.42〜0.57 ms、ない写しが 2.46〜2.88 ms、1 回は 17.70 ms で、ピラミッドの 1 チャンク（762 µs）より長いことがある。読んでいるワーカーは、その間フレームの M4 の仕事に加われない。フレームは呼び出し側だけでも終わるが、M4 に加わるワーカーが、読んでいる数（多くても 10 本）だけ減る。プールの `Dispose` は、処理中の読み（ワーカー 1 本につき 1 ページ）を待つ。測った値は 0.68〜1.00 ms（5 回）で、上限になる冷えた 1 ページの読みは最大 19.09 ms だった（§5.5.2 の「待ち」、`docs/benchmarks/r3b2-overlap-budget.md` の「4 本目」）
- 待つ間は、仕事が残っていれば呼び出し側が取り、残りがワーカーの手の中だけになったら、バッチの中の同期のオブジェクトのモニター（`Monitor.Wait` と、最後の仕事の `PulseAll`）で待つ。イベントの型（`ManualResetEventSlim`）を持たないので、バッチは破棄の要る型にならず、フレームで確保もしない
- **途中のプールの破棄**: `Extract` の途中でプールが `Dispose` されると、ワーカーは止まり、呼び出し側が残りの仕事をすべて取って終える。`ObjectDisposedException` は次の `Extract` から投げる
- **例外**: 系列の抽出が投げた例外は、その系列の失敗として残し、ほかの系列は続ける。すべての仕事が終わった後、系列の番号の最も小さい失敗の例外を、元のスタックのまま投げ直す（`ExceptionDispatchInfo`）。`AggregateException` にまとめないのは、まとめる確保をフレームの経路に置かないためである。どの系列が失敗したかは `M4Batch.GetError` で読める
- **スレッドの約束**: 1 つのバッチの `Add`・`Clear`・`Extract`・`GetResult`・`GetError` は、一度に 1 つのスレッドだけが呼ぶ（XML ドキュメントに書く。`RenderList` と同じ形）。プールのワーカーのスレッドから `Extract` を呼ぶと、そのワーカーが自分の仕事を待つことになるので `InvalidOperationException` を投げる
- **寿命**: `PlotWorkerPool` はコンストラクタで `threadCount` 本の専用のバックグラウンドスレッドを作り（0 以下は `ArgumentOutOfRangeException`）、仕事がないときはイベントで待たせる。スレッドを作れなければコンストラクタが例外を投げる。`Dispose` は新しい仕事を受け付けなくし（`BuildPyramid` は `ObjectDisposedException`）、処理中のチャンクを終えてからスレッドを join する。待ちのイベントはワーカーどうしで共有し、ワーカーは待ちに入る前に自分でイベントを戻す。戻す直前に来た合図は、待ちから出かけたほかのワーカーがまだ見ていないことがあり、消すとそのワーカーが仕事を残して眠り直す。そこで合図の数を数え、仕事を探し始めてから増えていたら、イベントを立て直してから探し直す（Issue #870）。`Dispose` がイベントを立てた直後に別のワーカーが戻すと、もう待ちに入りかけたワーカーが起こされずに残る。そこで、ループを出るワーカーは出るときにイベントを立て直す。最後にイベントを戻したワーカーも破棄を見てループを出るので、どのワーカーも破棄の後に眠り続けない（Issue #260。CI で 4 回に 3 回ほど、テストのクラスのプールの破棄が終わらなかった）。プールの破棄の後は、`Invalidate` されたチャンクも作り直されないので、プールのすべてのピラミッドの `Fault` を `ObjectDisposedException` にする（最初の構築が終わっていたものも）。残った仕事のピラミッドは未構築のままである。終わっていない `PrecomputeStats` のタスクも `ObjectDisposedException` で終わる。空間タイル索引も同じで、`Dispose` の後の `BuildSpatialIndex` は `ObjectDisposedException` を投げ、`Fault` がまだない索引の `Fault` を `ObjectDisposedException` にし、終わっていない `Completion` と `WhenComplete()` の `Task` をその例外で終える（§3.4）
- **CPU の配分（行 S4、要件 N-12）**: ワーカーは通常の優先度で走る。機械の混み具合を見て休むことも、優先度を下げることもしない。CPU の配分は OS に任せる。本数は変えない（`Shared` は `ProcessorCount − 1` 本、1 つの索引は最大 8 本）。構築に使う CPU を抑えたい利用者は、本数の少ないプール（`PlotWorkerPool(int threadCount)`）を作って渡す
  - **競合の横での動き**: 全論理プロセッサを使う通常の優先度の競合の横で、1e9 点の空間タイル索引を構築した（ワーカー 8 本、2 回）。競合の速さは構築のないときの 79〜80 %、構築は 97〜104 秒、その 2 回の 16.7 ms を超えたフレームは 0、別のスレッドからの `GC.Collect()` は最大 45〜80 ms だった（`docs/benchmarks/s4-yield.md`）。保証する値ではない。競合を並べない 3 回のうち 1 回には、86.4 ms のフレームが 1 つあった（原因は分かっていない。Issue #428）。負荷のある機械での構築の時間も保証しない（要件 P-2・P-15 の条件）
  - **譲る仕組みを持たない理由**: 2 つの方式を実装して測り、どちらも取らなかった（`docs/adr/0003-no-yield.md`）。裏の仕事の間だけ優先度を下げる方式は、競合の横で `GC.Collect()` が 2.1〜2.2 秒かかった（GC は、低い優先度のスレッドが安全な点に着くまで待つ）。混み具合を測って裏の仕事の合間に休む方式は、休みの段がいちばん低い 1 でも、1e9 点の構築が 786〜1,179 秒になった（休まなければ 97〜104 秒。休みの規則から計算すると約 200 秒で、差が方式の性質か実装の誤りかは分かっていない）
- `PlotWorkerPool.Shared` は初めて読まれたときに `ProcessorCount − 1` 本（最小 1 本）で作り、プロセスの終わりまで使う。`Shared` は `Lazy<T>`（`LazyThreadSafetyMode.ExecutionAndPublication`）で作る。`Shared` の `Dispose` は何もしない（XML ドキュメントに書く）
- ピラミッドの `Dispose` は、そのピラミッドの残った仕事を取り下げ、処理中のチャンクの終わりを待ってからブロックを解放する。プールとピラミッドの `Dispose` が待つのは処理中のチャンク 1 つ分（1 チャンク 2^20 要素の構築）で、不変条件 7 の例外である
- 空間タイル索引の `Dispose` は、その索引の残った仕事を取り下げ、処理中の仕事の終わりを待ってから、公開していない写しを解放する（§3.4 の「寿命」。一時ファイルを閉じるのはスレッドプールで、`Dispose` は待たない）。待つのは、多くても 8 つの単位か、単位に分けない 1 つの仕事（確保の仕事を含む）である。待つ前に構築を止めるので、書き込みの単位は 256 行以内に、`fallocate` のないファイルシステムの確保は 1 MB 以内に終わる（§3.4 の「寿命」）。プールの `Dispose` も、スレッドの終わりを待つ前に、登録された索引の処理中の構築を同じように止め（`PoolWork.OnPoolDisposing`）、ワーカーが処理中の索引の仕事を終えるのを待つ。どちらも不変条件 7 の例外である

### 8.2 フレームの経路

1. ワーカーの結果を取り込む（版の入れ替え）
2. ビューのアニメーションを進める
3. 配置が無効なら配置し直す（§4.6）
4. パネルごとに、データ層が無効なら幾何（M4・タイルの選択）を作り、GPU へ送り（量は画面で抑えられる）、データ層を描く
5. インタラクション層・オーバーレイを描く
6. 合成してホストの描画先へ渡す

`PlotEngine` のフレームは、1 の前に tick に入り（行 R3b4、§8.4 の「順」）、tick の印を渡した `RenderFrame` は、終わっていないフレームの数で tick を飛ばすかの決めに従い、飛ばすなら 1〜6 のどれも行わない（行 R3b4 の Issue #677、§7.1 の「tick を飛ばす」）。

各段の時間と GPU 時間をカウンタに記録し、計測（§9）と診断に使う。温まったフレームの経路はマネージドのアロケーションをしない（不変条件 3、要件 P-9）。温まったフレームの意味と、フレームの経路の構造の大きさの決まりは §8.5 にある。

### 8.3 時刻

時刻とタイマーは `TimeProvider` からだけ取る。`DateTime.Now`・`Stopwatch`・`Thread.Sleep` などは `BannedSymbols.txt` でビルドエラーにする（`HyperPlot.Wpf` と `HyperPlot.Testing` を除く）。テストは偽の `TimeProvider` で時刻を進め、実時間で待たない。

### 8.4 tick（行 R3b4、Issue #710）

tick は、ホストが表示の周期の 1 回に、同じバックエンドのビューを 1 度ずつ描く回である。同じバックエンドに描く計画は、1 つの tick の中で、GPU、常駐キャッシュ（`ResidencyCache`）、1 tick の送り、読みの場所を分け合う。行 R3b2 までの設計は、tick とは何か、誰が始めるか、どの資源が tick に属するかを決めていなかった。そのため資源ごとに別の数え（キャッシュのフレーム、描く tick、バックエンドのいちばん外のフレームの番号、WPF のビューの描いたフレームの数）と、別の「加わるか進めるか」の規則を置き、数えどうしの食い違いが 1 つずつ別の症状として出た（Issue #710 の根の原因。`.cursor/rules/similar-findings.mdc`）。この節は、tick を 1 つの形にする（Issue #710 の 2026-12-05 の決定。Grill の 1 回目から 3 回目）。§5.2・§5.3・§5.5.2・§7.1・§7.2・§7.5 の tick に関わる項は、この節の形を、それぞれの資源について書いたものである。

- **tick の物**: バックエンドごとに 1 つの `FrameTick`（Core の `HyperPlot.Rendering`）を置き、`IGpuBackend.Tick` で読む。`ResidencyCache`（`Images`）と `TextEngine`（`Text`）と同じく、Core の型をバックエンドが作って持つ。公開するのは型と `GpuTimeScale` だけで、ほかの口は internal である（エンジン、レンダラー、計画、キャッシュが使う。Issue #710 の 2026-12-05 の 3 回目の決定 4 の (a)）。作れるのは、Core の internal を読める D3D11 のバックエンドと試験のバックエンドである（`ResidencyCache` と同じ）。tick の物は次のものを持つ

  | 持つもの | 内容 | 詳しい所 |
  | --- | --- | --- |
  | tick の番号と印 | 今の tick の番号（`long`、0 から）と、tick を始めた印（印のない tick もある）。使い手は覚えない。入ったかは、使い手が持つ、自分が最後に入った tick の番号で見る | 下の「tick の始め方」 |
  | キャッシュのフレーム | 計画が描いた tick の番号。飛ばさない tick で最初の計画のフレームが始まるときに 1 つ進む | 下の「計画のフレーム」、§5.5.2 の「tick の数え方」 |
  | 飛ばす決め | 今の tick の決め（まだ決めていない、描く、飛ばすの 3 つ） | 下の「飛ばすもの」、§7.1 の「tick を飛ばす」 |
  | 1 tick の送り | 今の tick に送る予定に入れたバイトの数。`FrameUpload`（4,194,304 B、4.0 MiB）まで、描く順に使う | 下の「1 tick の送り」、§5.5.2 の「1 tick に送る量」 |
  | 読みの場所 | 求めた読み、読んでいる読み、読み終えたページの送り先（全部の点のページ 10 枚分、7,864,320 B、7.5 MiB）と、読みが最後に求められた所（`Wanted`） | 下の「tick の中の段」、§5.5.2 の「同時に読む数とステージング」 |
  | 計画のフレーム | 開いている計画のフレーム（多くても 1 つ）の始まりと終わり | 下の「計画のフレーム」 |
  | GPU 時間の倍率 | `GpuTimeScale`（`double`、既定 1.0 = 参照機） | 下の「倍率」 |
  | クロックを追う比（行 R3b5） | 生の点のフレームの測った GPU 時間 ÷ 見積もりの比（1 から始まり、1 を下回らない）と、フレームの番号と見積もりの組を時間が届くまで覚える環（128 組）、続けて比に入れた直近 2 フレームの比とその時刻、「試しが終わった」印（決定 29・32・33。フィールドで持つ）、戻す時間と、試す時間・次に試すまでの間を読む `TimeProvider`、比を取る下限・半分になる時間・試す時間・間の上限・組の幅の値（既定 4 ms・1 s・1.5 s・8 s・1.5 s、試験が置ける）。internal。試す時間と間の状態と、密度に替わった理由は、層ごとの切り替えの状態が持ち、tick の物は持たない | 下の「倍率」、§5.5.2 の「クロックを追う比」 |

  場所の表、記述子、LRU の順、ステージング、予算の並び（`PointBudget`）、計画の項目（`SharingPlan`）は、今までどおりキャッシュが持つ。キャッシュは、今のキャッシュのフレームの番号と 1 tick の送りの数を tick の物から読む。tick の物の状態はフィールドだけで、tick ごとに登録も確保もしない（不変条件 3）。実装では、tick の物はキャッシュが作って持ち（`ResidencyCache.Tick`）、`IGpuBackend.Tick` の既定の実装はバックエンドのキャッシュの tick の物を返す。D3D11 のバックエンドも同じものを返す。キャッシュの数えと tick の物が別の物に分かれることはない（行 R3b4 の実装、Issue #722）。読みの場所そのもの（求めた読みと読み終えたページの表）はキャッシュの `PointPages` に置いたままで、tick の物は、読みが数える段の番号（`Stage`。下の「tick の中の段」）を持つ
- **tick の物が持たないもの**: ワーカーのプール（Issue #710 の 2 回目の決定 3）。プールはエンジンとレンダラーの引数で、同じバックエンドのエンジンが違うプールを使えるので、バックエンドに 1 つの tick の物には置けない。読みは、プールのワーカーが壁の時計の時間で進める（§8.1 の「ページの読み出しの仕事」）。バックエンドのフレームのタイマーの輪と、いちばん外のフレームの番号も持たない。これは GPU の列の側の数で、`LastFrameTime` と `FramesInFlight`（§5.2）の元になる。行 R3b5 のクロックを追う比の環（§5.5.2 の「クロックを追う比」）は、フレームの見積もりを、バックエンドが振ったいちばん外のフレームの番号と組にして覚えるもので、番号は振らない（組にするのはバックエンドがフレームを閉じるとき。Issue #759 の決定 12）。いちばん外のフレームは、tick と関係なく `Clear`・`Draw`・`CreateRenderTarget` だけでもできる（§5.2 の「フレームと GPU 時間」）ので、番号を tick の番号にはしない（`design-decisions.md` の「tick: バックエンドに 1 つの tick の物と、ホストが渡せる印」）
- **使い手**: tick に入るのは、エンジンの `RenderFrame`（§7.1）と `HeadlessRenderer` の `Render`（§7.5）である。この節では、どちらも「使い手」と呼ぶ。仕様のないエンジン（何も描かずに戻る `RenderFrame`）は tick に入らない。マウスだけのフレーム（§5.4）は tick に入るが、計画のフレームを始めない（キャッシュのフレームを進めない）
- **tick の始め方**（Issue #710 の 1 回目の決定 1）: ホストは、`RenderFrame(TimeSpan? tick = null)` に tick の印を渡してよい。印は省略できる引数（型は `TimeSpan?`）で、公開の API に増えるのはこの 1 つである（Issue #710 の 2026-12-05 の 3 回目の決定 4 の (a)）
  - **印のある使い手**: 印が今の tick の印と違えば（今の tick に印がなければ、それも違うとみなす）、新しい tick を始める。同じなら、今の tick に加わる。WPF のビューは、`Dispatcher` ごとの `CompositionTarget.Rendering` の回の番号を、`TimeSpan` の tick の数として渡す（`TimeSpan.FromTicks`。§7.2、Issue #747 の 2026-12-05 の決定）。番号は、`Dispatcher` ごとのホストの資源（`HostResources`）が、自分の `Rendering` のハンドラーで 1 つ足す。ホストの資源は、ビューが 1 つもつないでいないときに最初のビューがつなぐ前につなぎ、つないだビューがなくなったら外す。`Rendering` はつないだ順にハンドラーを呼ぶので、1 回の `Rendering` のどのビューも、足した後の同じ番号を渡す。イベントの引数 `RenderingEventArgs.RenderingTime` は印にしない。CI の windows-latest では、その値が 15.625 ms 刻みだった（Issue #747 の CI の記録）。表示の更新が 64 Hz より速い機械では、続く 2 回の `Rendering` が同じ値になりうる（下の「同じ印が続くとき」）。印は等しいかを比べるだけで、時刻としては読まない。アニメーションの時刻は、今までどおりエンジンの `TimeProvider` から取る（§8.3、不変条件 8）
  - **印のない使い手**: 今までどおり、Core が呼ばれる順で見分ける。使い手が今の tick にもう入っていれば、今の tick に印があっても、印のない新しい tick を始める。入っていなければ今の tick に加わる（Issue #710 の 2026-12-05 の、PR #715 のレビューの直すべき点 4 のオーナーの決定）。A、B、A、B と呼べば tick は 1、1、2、2 で、A、A なら 1、2 である。印のない使い手（1 つのバックエンドに 2 つの `PlotEngine` を置くアプリ、入力の台本、ベンチの場面、ヘッドレス）は、行 R3b2 の形より悪くならない。呼ばれる順で見分けるときの tick のずれ（§5.5.2 の「tick のずれ」）は、印のない使い手だけに残る
  - **同じ印でもう一度入った使い手**: 新しい tick を始めず、今の tick の中でもう一度描く（下の「tick の中の段」）。キャッシュのフレームは進めず、1 tick の送りは今の tick の残りを使い、飛ばす決めにはそのまま従う（Issue #710 の 2026-12-05 の 3 回目の決定 4 の (f)）。WPF のビューは `Rendering` の回ごとに新しい番号を渡すので、表示の tick ごとに新しい tick を始める（Issue #747 の 2026-12-05 の決定）
  - 印のある使い手と印のない使い手が 1 つのバックエンドに混ざってもよい。新しい tick を始めるのは、次の 2 つだけである
    1. 印のある使い手が、今の tick の印と違う印を渡した（今の tick に印がなければ、それも違う）。新しい tick の印は、その印になる
    2. 印のない使い手が、今の tick にもう入っていた（今の tick に印があっても）。新しい tick に印はない
  - そのため、印のある使い手 M、印のない使い手 U、U、印のある使い手 M（同じ印）の順では、tick は 3 つになる。U の 2 度目が印のない新しい tick を始め、後の M は、今の tick に印がないので、もう 1 つ新しい tick を始める。どちらも 1 tick の送りを 0 に戻し、後の M は `FramesInFlight` を読み直す。これは、同じホストの tick に印のない使い手が 2 回入るときの、「1 つのホストの tick が 1 つの tick」の例外である（下の「1 tick の送り」、Issue #710 の 2026-12-05 の、PR #715 のレビューの直すべき点 4 のオーナーの決定）。印のない使い手が印のある tick に 1 回だけ入るなら（M、U、M）、tick は 1 つのままである。印のない使い手だけのときは、2 だけが働き、tick は今までどおりに見分けられる
  - ホストが印を渡さない間（ビューがすべて隠れているときなど）も、印のない使い手は、もう入った tick に入るたびに新しい tick を始めるので、キャッシュのフレームが進み、1 tick の送りの数も 0 に戻る
  - **同じ印が続くとき**: 印は今の tick の印とだけ比べる。M1、M2、M1 と渡せば、どれも新しい tick を始める。同じ印が続けば、後の呼び出しは前の tick の段になり、決め、キャッシュのフレーム、1 tick の送りは、印が変わるまで進まない。印が変われば次の tick が始まるので、印が変わり続けるホストで tick が終わらなくなることはない。表示の tick の時刻を印にすると、時刻の刻みが表示の周期より粗い機械では、2 つの表示の tick が同じ印になり、キャッシュのフレームと送りが時刻の刻みの速さで頭打ちになる。そのため、表示の tick を数えられるホストは、時刻でなく回の番号を渡す（上の「印のある使い手」、Issue #747）
- **tick の中の段**（Issue #710 の 1 回目の決定 3）: 待つヘッドレスの `Render` の回（§5.5.2 の「ヘッドレス」）と、同じ印でもう一度入った使い手の描画は、1 つの tick の中の段である。段は tick を進めず、キャッシュのフレームも進めない。今の tick に使った項目の印（§5.5.2 の「今のフレームで使ったもの」）、1 tick の送り、予算の合計と tick の時間の和に入るほかの計画の最後の値、飛ばす決めは、段をまたいで同じである。そのため、待つ `Render` が何回回っても、ほかの計画は静かな計画にならない（§5.5.2 の「予算の合計」）。読みの場所と「求めた」（`Wanted`）は、段ごとに数える。段の初めに、前の段で求められなかった「求めた」読みを取り下げ、前の段で求められなかった読み終えたページを送らずに空ける（キャッシュのフレームを進めるときの規則を、段を単位に行う）。待つ `Render` の段は、今までどおり 1 tick の送りの枠を見ない（§5.5.2 の「1 tick に送る量」）
  - **段の見分け方と段の番号**（行 R3b4 の実装、Issue #722）: 計画の項目（`SharingPlan`）は、最後に描いたキャッシュのフレームの番号を覚える（今までどおり）。計画のフレームを始めるときにキャッシュのフレームを進めず、計画がこのキャッシュのフレームにもう描いていれば、段を始める。tick の番号は覚えない。待つ `Render` の 2 回目からの回と、同じ印でもう一度入ったエンジンの計画がこれに当たる。飛ばした tick に描き直す計画（まだフレームを描いていないエンジンが同じ tick にもう一度描く場合など）も、キャッシュのフレームが進まないので段になる。tick の物の段の番号（`Stage`）は、キャッシュのフレームを進めるときと段を始めるときに 1 つ進み、読みの「求めた」（`Wanted`）と「断った」はこの番号で数える。LRU の順（今のフレームで使ったもの）は、今までどおりキャッシュのフレームの番号で数える。段の初めには、読みの数（取り逃し、予定、探し、待ち）を 0 に戻すが、そのフレームに使ったページの数は戻さない。計画が「フレームに 1 回」だけ行うこと（密度の切り替えの入りと選び、点の予算の始めと決め、層の集め、密度の面の用意、索引の点の調べ、`PlotPlan` の持ち越しと調べ）は、段の番号で 1 回に数える。キャッシュのフレームで数えると、待つ `Render` の 2 回目からの回でこれらが走らず、前の回の決めが残るからである。ほかの計画の項目を数える範囲（キャッシュのフレームが 1 つ前までの計画）は、キャッシュのフレームで数える。帰結: 前の tick のタイルのバイト（§5.5.2 の「予算の合計」）も、キャッシュのフレームで数えるので、待つ `Render` の後の回は、同じ `Render` の前の回が使ったタイルを前の tick のタイルに数えない（行 R3b2 では、回ごとにフレームが進んだので数えた。`PointBudgetTests.Sum_CountsTheRasterTilesOfTheLastFrame` は、3 回目の `Render` でそれを見る）
  - **飛ばした tick に描く計画**（行 R3b4 の実装、Issue #722）: 飛ばすと決めた tick に描く計画（まだフレームを描いていないエンジン、印のない使い手）は、キャッシュのフレームを進めず、今のキャッシュのフレームに加わる。キャッシュのフレームがまだ 0 のとき（最初の計画のフレーム）だけは進める。キャッシュを自分だけで持つ計画（バックエンドのない計画、試験）は、`Render` のたびに印のない新しい tick を始める
  - 待つ `Render` が 10 ページ分を送るのに 2 回かかること（Issue #694）は、段ごとに数えることで 1 回になる見込みである。回の上限（Issue #688、PR #699 の 8 × ⌈予算 ÷ 読みのバイト⌉）の係数 8 は、1 回になったことを測ってから見直す。4 は見込みで、Issue #688 の決定の最初の値である。その値は 1 回に 10 ページ分を送る前提で組まれていた（`design-decisions.md` の「待つヘッドレスの `Render` の終わり」の Rejected の「係数 4」）。読みの寿命と場所の大きさは変えない（下の「読みの寿命と読みの場所」）
  - **測った結果**（行 R3b4 の実装、Issue #722）: 段ごとに数えても、1 回にはならなかった。40 ページ（`NullBackend`、ワーカー 3 本、読みの場所 10）の待つ `Render` は、Issue #688 の実装のときと同じ 8 回で、10 ページ分に 2 回かかる（`PointPagesTests.HeadlessRender_FortyPages_RoundsOfTenPages`）。ある回が送るのは前の回が読み終えたページで、その読みの場所が空くのはその回の `Draw` の中の `Sent` の後であり、その回の記録が求める次の読みは、場所が空く前に断られるからである。段ごとに数えることは、読みの「求めた」を回ごとに見るだけで、場所の空く時を変えない。そのため回の上限の係数 8 は変えない。PR #737 では、1 回に 10 ページ分を送るには読みの寿命か場所の大きさを変える必要があり、上の決定の外であると見て、Issue #694 に問いとして書いた
  - **求め直し**（Issue #742 の 2026-12-05 の決定 1・5）: Grill は、読みの寿命も場所の大きさも変えずに、待つ `Render` が回の `Draw` の後に、その回に場所がなく断られた読みを求め直す形にした（§5.5.2 の「ヘッドレス」の「断られた読みの求め直し」）。`Sent` が場所を空けた後に同じ回の中で求めるので、40 ページの `Render` は 5 回で終わる（`PointPagesTests.HeadlessRender_FortyPages_RoundsOfTenPages`）。§9 の計測では、1e8 点の全体表示の `Render` が 40 回から 21 回になった。1 回に 10 ページ分を送ると測れたので、回の上限の係数を 4 にした（決定 5）
- **計画のフレーム**（Issue #710 の 1 回目の決定 2。走査の前に始めることは Issue #710 の 2026-12-05 の 3 回目の決定 4 の (d)）: 計画（1 つのプロットの計画か図の計画。§5.5.2 の「キャッシュを分け合う計画」）は、層を記録するときと記録せずに前のリストを描くときに、その `Render` の初め（走査の前）に tick の物で計画のフレームを始め、`Render` の終わりで閉じる。行 R3b2 では、計画は走査と抽出の後（`Finish`）にキャッシュのフレームに入っていた。走査の前に始めるのは、走査の中で利用者のコード（`IScale`）が別の計画を描く再入も、開いたフレームの中で分かるようにするためである。始めると閉じる構造体（`FrameScope` と同じ形で、確保しない）を `using` で持つので、`Render` が例外で抜けても閉じる。待つ `Render` は、最初の回で始め、最後の回の後に閉じる。回は段である。飛ばさない tick で最初に始まった計画のフレームが、キャッシュのフレームを 1 つ進める（前のフレームに使ったタイルの場所の数を残し、使った数を 0 にし、読みを取り下げる。§5.5.2 の「tick の数え方」）。同じ tick に後から始まる計画のフレームは、今のキャッシュのフレームに加わる。図のプロットの計画は、計画のフレームを始めない（図の計画が 1 つ始める）
  - **再入**: 開いている計画のフレームがあるのに、別の計画が計画のフレームを始めたら（同じスレッドの中の再入。利用者の `IScale` が、走査の途中で同じバックエンドの別のエンジンを描くなど）、始めた側の `Render` は `InvalidOperationException` を投げる。開いている計画の状態（予算の並び、走査した層）は変えない。同じ計画の `Render` が、自分の開いている計画のフレームの中で始まったとき（利用者の `IScale` が、走査の途中で自分のエンジンを描くなど）も、内側の `Render` は `InvalidOperationException` を投げ、開いている計画の状態（tick の番号、キャッシュのフレーム、1 tick の送りの数、記録）は変えない（PR #737 のレビュー、オーナーの決定、2026-12-05）。待つ `Render` の回は、自分の開いた計画のフレームの段で、tick に入り直さないので、この検査に当たらない。検査は、使い手が tick に入る前に行う（行 R3b4 の実装、PR #737 のレビュー）。印のない使い手がもう今の tick に入っていると、入ることが新しい tick を始めて、開いているフレームの tick の番号、決め、1 tick の送りの数を変えてしまうからである。終わりがあるので、再入は数えの中で分かり、Debug のビルドだけの検査（Issue #671 の形）は要らない。検査は比べ 1 つで、どのビルドでも行う（Issue #710 の 1 回目の決定 2、Issue #710 の 2026-12-05 の 3 回目の決定 4 の (c)）
  - **途中の破棄**: tick の物は使い手を覚えないので、エンジンかレンダラーの `Dispose` が tick の途中に来ても、tick の物から消すものはない。今の tick の番号、印、決め、1 tick の送りはそのまま残り、ほかの使い手が同じ tick を続ける。計画のフレームの途中の破棄（利用者の `IScale` が走査の中で自分のエンジンを破棄するなど）では、計画のフレームは `using` で `Render` を抜けるときに閉じるので、開いたまま残らない。破棄した計画の項目、読み、ページは、今までどおり計画の `Release` と `Drop` が取り下げる（§5.5.2）
- **飛ばすもの**（Issue #710 の 1 回目の決定 4。印のない使い手が飛ばさずに `Flush` で待つことは Issue #710 の 2026-12-05 の 3 回目の決定 4 の (b)）: tick を飛ばすのは、表示のホストだけである。印は表示の tick を持つホストのしるしとし、印を渡した `RenderFrame` だけが飛ばしうる
  - 1 つの tick の中では、印を渡して最初に入ったエンジンが、バックエンドの `FramesInFlight`（§5.2）を読んで決める。2 以上なら飛ばす。後から入る印のあるエンジンは、読まずにその決めに従う。まだフレームを描いていないエンジンは、決めが飛ばすでも描き、決めは変えない（§7.1 の「tick を飛ばす」、PR #705 のオーナーの決定、2026-12-05）。読みは tick に 1 回である。Issue #704 の読みの待ちは、計測の場面の読みから来ていた（下の「終わっていないフレームの数え方」）。印が違えば新しい tick なので、前の tick の決めに従うエンジンはない（PR #705 のレビューの問い 1 の「遅れたエンジン」）
  - 印のない `RenderFrame`（入力の台本 `InputScript`、ベンチの場面、印を渡さないアプリ）と `HeadlessRenderer` の `Render` は、飛ばさず、決めも数も読まない。GPU が詰まれば、今までどおり、フレームを閉じるときの `Flush` の中で待つ（§5.3 の「残る待ち」、不変条件 7 の例外）。呼んだら必ず描くので、同じ入力から同じ画素が出る（不変条件 11、PR #705 のレビューの問い 2）。PR #705（de0b56a）の `PlotEngine.RenderFrame` は印を持たず、どの呼び出しも `JoinTick` で数を読んで飛ばしえた。行 R3b4 の実装（Issue #722、PR #737）が、`RenderFrame(TimeSpan? tick = null)` にして、印のない呼び出しを飛ばさず数も読まない形に直した
  - **飛ばす道と喪失**: 飛ばす道はバックエンドのフレームを開かないので、フレームを閉じるときの喪失の検査（§5.3 の「デバイスの喪失」）を通らない。そこで `FramesInFlight` は、数が 1 以上のとき、デバイスの喪失を読む（D3D11 は `GetDeviceRemovedReason` を 1 回）。取り除かれていれば、ほかの呼び出しと同じく、バックエンドを喪失の状態にして `GpuDeviceLostException` を投げる（§5.2。PR #705（17eb152）が入れる）。決めは数を読み終えてから置くので、投げた `RenderFrame` は tick の決めを置かない（PR #705（17eb152）の `ResidencyCache.JoinTick` も、tick を進める前に数を読んだ。行 R3b4 の実装（Issue #722、PR #737）が、これを tick の物の決めに移した）。同じ tick に次に入るエンジンか、次の tick の最初のエンジンが数を読み直し、喪失で 0 になった数で描き、`BeginFrame` がデバイスを作り直す。数が 2 以上のまま残り、外のフレームを持たないエンジンが飛び続けることはない（PR #705 のレビュー、Issue #710 の 2026-12-05 の 3 回目の決定 4 の (e)）。投げた `RenderFrame` は、フレームを求め直さない（`FrameRequested` を出さない）。`RenderFrame` は初めに自分の求めを下ろし、飛ばす道だけが求め直すので、投げた道は求めを残さない（PR #705 の de0b56a の `PlotEngine.RenderFrame`）。求め直すのはホストで、WPF のビューは、`RenderFrame` が投げた `GpuDeviceLostException` を受けて写しの型を捨て、次の tick に描くことを求める（de0b56a の `HyperPlotView.Lost`。§7.2）。ほかのホストと自前のループは、例外を受けたら次の tick に `RenderFrame` を呼ぶ
- **1 tick の送り**（Issue #710 の 2 回目の決定 1。tick の初めに 0 にすることは Issue #710 の 2026-12-05 の 3 回目の決定 4 の (i)）: 1 tick の送りの数は tick の物が持ち、tick を始めるときに 0 にする。分け方は描く順のままで、先に描く計画が枠を使えば、後の計画のタイルとページは次の tick に回る。tick の印を渡すホストでは、1 つのホストの tick が 1 つの tick なので、ホストの 1 tick の送りが 4,194,304 B を超えることはない。印を渡さない使い手だけのバックエンドでは、tick がずれている間、ホストの 1 tick が 2 つの tick にまたがり、超えうる（§5.5.2 の「tick のずれ」）。印のあるホストでも、同じホストの tick に印のない使い手が 2 回入ると、2 回目が印のない新しい tick を始めるので、ホストの tick が 2 つ以上の tick にまたがり、ホストの 1 tick の送りが 4,194,304 B を超えうる（例外。上の「tick の始め方」、Issue #710 の 2026-12-05 の、PR #715 のレビューの直すべき点 4 のオーナーの決定）。後の計画が待たされ続けること（§5.5.2 の「1 tick に送る量」）は、行 R3b4 の限界として持つ。後に描く計画の送りが、先の計画のパンの間ずっと 0 B のまま、その計画の暫定の印が先の計画のパンが止まるまで消えないことを、計測か報告が示したら、分け方を Grill で問い直す（`docs/roadmap.md` の行 R3b4）。行を閉じる計測（Issue #758、`docs/benchmarks/r3b4-shared-gpu.md` の「1 tick の送り」）では、この条件は起きなかった。後の計画は先の計画のパンの間に送りを受け、ジャンプから 28〜33 tick で暫定の印が消えた
- **倍率**（Issue #710 の 2 回目の決定 2、Issue #710 の 2026-12-05 の 3 回目の決定 3 と 4 の (g)）: 機械の速さの倍率 `GpuTimeScale` は、tick の物に 1 つ置く。同じ GPU に違う値を置く設定の誤りは起きない。エンジンとレンダラーの `GpuTimeScale` は外す。WPF のビューの `GpuTimeScale` は、ビューのエンジンのバックエンドの値を読み書きする普通のプロパティで、依存関係プロパティにしない（§7.2、Issue #710 の 2026-12-05 の 3 回目の決定 3）。同じ `Dispatcher` のビューは 1 つのバックエンドを共有するので、どのビューで置いても、全部のビューに効く。`FrameTick.GpuTimeScale` そのものはスレッドを確かめない（バックエンドが確かめないのと同じ）。ビューの `GpuTimeScale` は、置く前にビューのスレッドを確かめ、ほかのスレッドからは `InvalidOperationException` を投げる（行 R3b4 の前のエンジンの `GpuTimeScale` と同じ。PR #737 のレビューの問い 1）
  - 正の有限の値でなければ `ArgumentOutOfRangeException` で、値は変わらない。バックエンドを使うスレッドから置く（検査しない。§5.3 と同じく XML ドキュメントに書く）
  - 描く計画は、tick の時間の和（§5.5.2）に、決めのときのこの値と、下のクロックを追う比の積を掛ける。計画は、最後の決めに使った利用者の値（比は含めない）を覚え、次のフレームで今の値と違えば、マウスだけのフレームのために残したプロット（§5.4）を使わずに記録し直し、覚えた描き方を新しい値で判定し直す。同じ値なら何もしない
  - 値を置いても、tick の物はエンジンを知らないので、フレームを求めない。ビューの `GpuTimeScale` を置くと、そのビューのエンジンがフレームを 1 回求める。ほかのエンジンとレンダラーは、次に描くときに新しい値を使う
  - バックエンドの `LastFrameTime`（§5.2）もバックエンドに 1 つなので、測ったフレームの時間と置く値は同じ GPU のものになる
  - **クロックを追う比**（行 R3b5、Issue #759 の決定 8・9）: tick の物は、利用者の値とは別に、GPU のクロックを追う比を 1 つと、見積もりの環（128 組）と、戻す時間を読む `TimeProvider` を持つ（internal。Issue #759 の決定 12・13・16）。印を渡す `RenderFrame` の計画だけが比を読み、利用者の値との積を、利用者の値が効くところ（切り替えの境目、戻りの条件、パネルの和、tick の和）に掛ける。点の数の上限と予算には掛けない。印のない `RenderFrame` と `HeadlessRenderer` は比を 1 とする（決定 10）。比が変わっても記録し直さず、残したプロットも捨てない（決定 11）。比の取り方、上げ下げ、試しに戻すこと（Issue #759 の決定 18〜21・25）は §5.5.2 の「クロックを追う比」にある。比を上げるために、tick の物は、続けて比に入れた直近 2 フレームの比と、それが届いた時刻と、「試しが終わった」印をフィールドに持つ（決定 25・29・33。固定の大きさで、フレームの経路で確保しない。デバイスを失ったときは環とともに空にする）。比を取る下限 4 ms、半分になる時間 1 s、試す時間 1.5 s、間の上限 8 s、組の幅 1.5 s は、tick の物の internal の既定値で、試験は internal の口で置ける（決定 27）。試す時間と次に試すまでの間と、密度に替わった理由（時間か、点の数か予算か。決定 23）は、層の切り替えの状態が層ごとに持ち、時刻はこの `TimeProvider` で読む。公開の API は足さず、利用者の値は今のまま残る。比を追うのを止めるスイッチは作らない
- **順**: 印のある `RenderFrame` が tick の中で行うことの順は次のとおりである（§8.2 の 1〜6 は、この 4 の中にある）
  1. 仕様がなければ、何もせずに戻る（tick に入らない）
  2. tick に入る（上の「tick の始め方」）
  3. 飛ばす決めに従う。この tick でまだ決めていなければ、`FramesInFlight` を読んで決める（喪失を見つければ投げ、決めを置かない）。飛ばすなら、何も送らずに戻る（§7.1 の「飛ばした tick」）
  4. §8.2 の 1〜6 を行う。バックエンドのフレームはアニメーションを進めた後に開き、計画のフレームは計画の `Render` の初め（走査の前）に始める（マウスだけのフレームは始めない）。どちらも終わりで閉じる

  印のない `RenderFrame` は 3 を行わない。`HeadlessRenderer` の `Render` は、印のない形で 2 と 4 を行い、待つ `Render` の回を 4 の中の段にする

  ```mermaid
  flowchart TD
    Enter[使い手が入る] --> Stamp{印がある}
    Stamp -- ある --> Same{今の tick の印と同じ}
    Same -- 違う --> NewTick[新しい tick を始める]
    Same -- 同じ --> Join[今の tick に加わる]
    Stamp -- ない --> Joined{今の tick にもう入っている}
    Joined -- 入っている --> NewTick
    Joined -- 入っていない --> Join
    NewTick --> Decide
    Join --> Decide{印を渡した RenderFrame}
    Decide -- はい --> Skip{tick の決め: 飛ばす}
    Decide -- いいえ --> Draw[描く]
    Skip -- はい --> Return[何も送らずに戻る]
    Skip -- いいえ --> Draw
  ```

- **閉じる症状と残る限界**: Issue #710 の事実の表の症状ごとに、この形で閉じるか、限界として残るかは次のとおりである

  | 症状 | この形で | 理由 |
  | --- | --- | --- |
  | Issue #671（同じスレッドの中の再入） | 閉じる | 計画のフレームに終わりがあるので、開いたフレームの中で別の計画が始めれば分かり、`InvalidOperationException` になる。Debug の検査は要らない |
  | Issue #694（待つ `Render` が 10 ページ分に 2 回かかる） | 閉じた。回の数え方は PR #737、回数は Issue #742 の求め直し | 回は tick の中の段で、キャッシュのフレームを進めず、ほかの計画も静かにならない。読みの場所と「求めた」を段ごとに数える。読みの寿命と場所の大きさは変えない（3 回目の決定 1）。PR #737 で測ると 10 ページ分に 2 回のままだった（40 ページで 8 回。上の「測った結果」）。Issue #742 の決定 1 で、回の `Draw` の後に断られた読みを求め直す形にした。実装の後は、40 ページを 5 回、1e8 点の全体表示を 21 回（直す前は 40 回）で送る（上の「求め直し」、§9） |
  | Issue #688（回の上限の係数 8） | 見直した。係数を 4 にした | #694 は段ごとに数えても 1 回にならなかったので、PR #737 は係数を 8 のままとした（4 は 1 回に 10 ページ分を送る前提の値で、その前提が成り立たなかった）。Issue #742 の決定 5 に従い、求め直しの実装（Issue #694）で 1 回に 10 ページ分を送ると測れたので、4 にした（既定の予算で 142 回と層の数、予算 40 ページで 18 回） |
  | Issue #641（選択の場面の GPU のフレームの較正） | 閉じた（場面を直した） | 真因は、場面が自分のフレームと GPU のフレームの番号の対応を、時間が届く時機から決めていたことである。設計どおり測らないフレーム（組がすべて処理中、disjoint、デバイスの喪失。§5.2）が 1 つあると、対応が崩れる。組が 4 つだった間（Issue #675、PR #678 で 128 組にした）は、それがよく起きた。選択の場面と `views` の場面は、ほかの場面（Issue #697）と同じく、各 `RenderFrame` の前に `D3D11Backend.FramesBegun` をそのフレームの GPU の番号として記録し、届いた時間をその記録で場面のフレームに戻す。測らないフレームは、時間の欠けたフレームとして数に出る |
  | Issue #702 の 1（`Reads_TwoEnginesInTurn_ClearAsAlone` が揺れる） | 閉じる（試験を直す。PR #703） | 読みの時機ではなかった。真因は 2 つで、どちらもプールが tick の外で決めていた。1 つは、確定のスナップショットを出した索引が、その後に密度のタイルをプールで作り、それまで層が暫定のままなこと（試験は読みしか待たなかった）。もう 1 つは、A と B が確定のスナップショットを同じ tick に走査すると、6 ページ（4,718,592 B）が 1 tick の送り（4,194,304 B）を超え、B の最後のページが次の tick になること（「1 tick に送る量」）。試験は、両方の索引ができてから数え、B が 1 tick 多いことを期待する（`Reads_TwoEnginesInTurn_KeptThroughTheTick`） |
  | Issue #702 の 2（E2E の場面が tick の間隔を見ない） | 閉じない（限界）。場面の見張りは、Issue #702 のコメント「2 の決定」と「2 の決定 4〜6」（2026-12-05）の決定 2〜6、「2 の決定 7・8」（2026-12-05）の決定 7 | ベンチの場面は印を渡さない使い手で、tick の周期を Core は知らない。場面が自分で間隔を記録する。場面は、タイマーの求めを電力の抑えで無視されないように断ってから、刻みを 1 ms に求める。眠るたびに、求めた時刻からどれだけ遅れて起きたかを記録する。求めが効けば遅れは 1 ms ほど、無視されれば 15.6 ms まで遅れる。回ごとに間隔の p50・p95・平均と遅れの p50・p95・最大を出し、遅れの p95 が 4 ms を超えた回は数えない（`benchmarks/Shared/TickTimer.cs`）。間隔では決めない。決まった時刻まで 1 ms ずつ眠る形は、求めが無視されても間隔の p50 が 15.6 ms のままで、フレームが 16.7 ms より重い場面は、求めが効いていても間隔が長い。回を流すスクリプトは、その回を 2 回までやり直す |
  | Issue #704（`FramesInFlight` の読みがドライバの中で 1〜2.7 ms 待つ） | 答えた（3 回目の決定 2）。場面の直しは実装 | 読むのは、印を渡して tick に最初に入ったエンジンだけで、tick に 1 回である。待ちは `lead` の場面の 1 ms ごとの読みから来ていた（下の「終わっていないフレームの数え方」）。場面の読みは行 R3b4 の実装でやめた（Issue #704。GPU が終えた時刻はフェンスで見る） |
  | Issue #709（深いパンで読みが取り下げられ、読んだページが送られない） | 閉じる（限界として記録） | 計画を分け合わない 1 つの計画でも起きる。原因は、Shrink が New の読みの場所を取ることと、読みの途中で送り直しが要らなくなり `Wanted` が新しくならないことで、寿命ではなかった。場所を広げても寿命を延ばしても良くならないので変えない（下の「読みの寿命と読みの場所」、3 回目の決定 1） |
  | PR #705 の問い 1（遅れたエンジンが前の tick の決めに従う） | 印のあるホストでは閉じる | 印が違えば新しい tick で、最初のエンジンが数を読み直す。印のない使い手は飛ばさないので、古い決めに従うエンジンはない |
  | PR #705 の問い 2（`InputScript` と飛ばしたフレーム） | 閉じる | `InputScript` は印を渡さないので飛ばさない。台本は飛ばしたフレームで終わらず、フレームを待つ段も空回りしない（不変条件 11） |
  | PR #705 のレビューの直すべき点 1（飛ばす間のデバイスの喪失） | 閉じる（PR #705（17eb152）が入れる） | `FramesInFlight` が数 1 以上で喪失を読み、失っていれば投げる。決めは置かれず、次に入るエンジンが 0 を読んで描く |
  | PR #705 のレビューの細部（組を始められないと数えなくなる） | 閉じる（PR #705（17eb152）が入れる） | 問い合わせを作れなければデバイスの失敗として投げる（2026-12-05 の持ち主の決定）。輪は全部あるかないかで、欠けた組で止まらない（§5.3 の「数えないフレーム」） |
  | ホストの 1 tick の送りが 4 MiB を超える（§5.5.2 の「tick のずれ」） | 印のあるホストでは閉じる。ただし、同じホストの tick に印のない使い手が 2 回入るときは例外。印のない使い手だけでは限界 | 1 tick の送りは tick の物にあり、印のあるホストの tick はホストの tick と同じである。例外のときは、印のない使い手の 2 回目が新しい tick を始める（§8.4 の「tick の始め方」、Issue #710 の 2026-12-05 の、PR #715 のレビューの直すべき点 4 のオーナーの決定） |
  | 倍率の違うエンジンが同じ GPU を分け合う | 閉じる | 倍率はバックエンドに 1 つ |
  | 待つ `Render` の間にほかの計画が静かになり、画像が近くの計画に依存する | 閉じる | 回は段で、ほかの計画の値は回をまたいで和に入る |
  | 後に描く計画が、先の計画のパンの間、1 tick の送りを待たされ続ける | 限界（行 R3b4） | 送りは描く順のまま（2 回目の決定 1）。問い直す条件は上の「1 tick の送り」と `docs/roadmap.md` の行 R3b4。行を閉じる計測（Issue #758）では起きなかった |
  | 1 tick の送りがドライバの上限（参照機でおよそ 64 回の `Flush`）に届く | 限界 | §5.3 の「残る待ち」のまま |

- **読みの寿命と読みの場所**（Issue #710 の 2026-12-05 の 3 回目の決定 1）: 読みの場所（全部の点のページ 10 枚分、7,864,320 B）も、読みの寿命（キャッシュのフレームで数え、直近のフレームで求められなかった読みを取り下げる。§5.5.2 の「要らなくなった読み」）も、今のまま変えない。暫定のフレームと、戻りの後に印が消えるまでのフレームの扱いも変えない
  - **読んで捨てるページ**（限界）: 深いパンの戻る向き（段 0 → 1 の、縮める送り直しが出る区間）では、読み終えたのに送らずに捨てるページが出る。画面には出ない I/O の無駄である。原因は次の 2 つで、どちらも 1 つの計画、1 つのエンジンでも起き、tick を分け合う計画によらない（Issue #709 の 2026-12-05 の Result）
    1. 縮める送り直し（Shrink）が、同じ記録の中で少し前に求めた新しいページ（New）の読みの場所を取る。12 回の和で 3,845 回あり、逆（New が Shrink の場所を取ること）は、コードの決まりで起きない。Shrink の場所のために手放した New のページは 1,207 枚だった
    2. 読みの途中で送り直しが要らなくなり、`Wanted` が新しくならない。観測: フレームの初めに手放した 1,698 枚のうち 1,674 枚は、次のフレームでもページを求められていたが、ページは GPU にあり、送り直しが要らなくなっていた（`Rebuilds` が偽）ので、`Wanted` が新しくならず、その次のフレームの初めに手放された。推定: 要らなくなったのは、送り直しをキャッシュの残りが `FrameUpload` より少ない間だけ行う（§5.5.2 の「送り直し」）ので、送った Shrink が場所を空けて条件が外れたためと見る。条件が外れたこと自体はログに取っておらず、段が戻りの間に変わらないことからの推定である。変えない理由（下）は、この推定によらず、場所と寿命を変えた形を測った数による
  - **寿命は原因ではない**: 手放した読み 2,905 個は、どれも求めたキャッシュのフレームの中で読み終えた（求めてから 2 ms 未満が 2,081 個、4 ms 未満が 823 個、8 ms 未満が 1 個。フレームは 16.7 ms）
  - **変えない理由**: 読みの場所を 20・40 ページに広げると、手放すページはかえって増え（1 回に 679〜1,274 枚。変えない形は 142〜390 枚）、求めてから 3 フレーム以上後に送ったページが、送ったページの 26〜34 % になった（変えない形は 0）。寿命を 1・2 フレーム延ばすと、フレームの初めに手放すページは減るが（+2 で 1 回に 50〜78 枚）、取り下げは減らなかった。どの形でも、暫定のフレーム（変えない形で 256〜337）と、戻りの後に印が消えるまでのフレーム（変えない形で 46〜98、1 回は消えない）は、変えない形の回の間の幅の中で、良くなったとは言えなかった
  - **条件**: 一様な 4.4e7 点、1 部分、1 DIP、不透明度 0.6、1,920 × 1,080、ハードウェアで描く、比 2、帯 0.8、辺の 0.8 のパンを 2 回、16.7 ms の周期で 600 フレーム（`share pan`。`docs/benchmarks/r3b2-overlap-budget.md` の 7 本目の「戻る向きのパン」と同じ場面）。NativeAOT の Release で、試作のブランチ `spike/709-read-life` の 2b10027（タグ `r3b4-read-life-spike`）。変えない形 12 回、ほかの形 3 回ずつを交互に流し、ほかのプロセスは 2.47〜15.41 コアだった。2 つの計画が 1 つのキャッシュを分け合うときの数と、1e9 点の場面は測っていない
- **終わっていないフレームの数え方**（Issue #710 の 2026-12-05 の 3 回目の決定 2）: 1 tick に 1 回、印を渡して tick に最初に入ったエンジンが、イベントの問い合わせで数える今の形のまま変えない（§5.3 の「数え方」）
  - **1〜2.7 ms の待ちの元**: Issue #704 と Issue #686 の記録の、`GetData` の 1〜2.7 ms の待ちは、計測の場面（`lead`、PR #705 の `LeadScene`）が tick の間に約 1 ms ごとにタイマーを読んでいた（`Poll`）ために起きた。場面の読みを止めると、0.3 ms を超える `GetData` は 1 回もなかった（12 回、WPF の形 2 回を含む。tick の初めの読みは最大 0.170 ms、フレームを閉じる段の読みは最大 0.100 ms）。同じ時間帯に交互に流した、場面の読みのある回では、tick の初めの読みの 25〜304 回が 1.04〜2.52 ms 待った（Issue #704 の 2026-12-05 の Result。RTX 3060 Ti、NativeAOT の Release、試作のブランチ `spike/704-inflight-read` の 1dd03bc、タグ `r3b4-inflight-read-spike`）
  - 待つのは、問い合わせの種類によらず、1 回の読みで最初に呼ぶ `GetData` だった。`Disjoint` だけを読む形も、同じ幅（1.07〜2.53 ms）で待った。フレームを閉じるときだけ読んで数を持つ形は、飛ばした tick がフレームを閉じないので数が減らず、エンジンが飛ばし続けた（`design-decisions.md` の「tick: バックエンドに 1 つの tick の物と、ホストが渡せる印」）
  - `lead` の場面の 1 ms ごとの読みは、行 R3b4 の実装（Issue #704）でやめた。場面は、描いたフレームが閉じるたびに、フェンス（`ID3D11Fence`）に「フレームの番号 + 1」を置いて送り、自分のスレッドでフェンスのイベントを待って、GPU がフレームを終えた時刻を記す。場面はタイマーの問い合わせを読まない。終わっていないフレームの数は製品の道（tick の初めの 1 回）だけが読み、GPU 時間はその読みとフレームを閉じる段の読みが試験の口に渡す。読みをやめた後の計測は `docs/benchmarks/r3b4-shared-gpu.md` の「`lead` の場面の読み（Issue #704）」にある。同じ問い合わせを高い頻度で読み続ける道（アプリが自分で回す読み）では、この待ちが起きうる（限界。ドライバの中のどの待ちかは分けていない。AMD と Intel の GPU は測っていない）

### 8.5 フレームの経路の構造の大きさ（行 R3b1、Issue #711）

不変条件 3 と要件 P-9 の「定常」と、この設計の「温まった後」は、この節の「温まったフレーム」を指す。要件 P-9 の行にも同じ定めを書き、初めて描くビューと初めて整形するラベルのフレームが 0 バイトの外になることを、オーナーが承知したと記した（PR #717 のレビュー、Issue #711 の決定 3、2026-12-05）。フレームの経路の構造は、この節の 3 つの決まりで大きさを決める（Issue #711 の決定、2026-12-05）。

行 R3b1 までの形は「使い回し、足りなければ 2 倍にする」で、構造の大きさはそれまでに見た最大の要りで決まった。その要りは、送りが GPU に届く時期、常駐のページの数、初めて見るラベルで増える。そのため確保が止まるフレームがデータと時間で変わり、台本の 2 周目でも確保が出た（Issue #528・#580）か、測った窓の中で止まらなかった（Issue #608・#700）。Issue #711 の段の分け（下の「段の分け」）では、説明できた確保はどれも、使い回す構造が初めてその大きさを超えた 1 度の伸びか、文字のキャッシュの新しい項目だった。

**温まったフレーム**: 次の 2 つを満たすフレームである。

1. そのフレームが使う構造の上限が分かるできごと（下の決まり 1 の表の「取る時」）が、前のフレームまでに済んでいる
2. そのフレームが描くビュー（パネルの大きさ、ビューの範囲、層の描き方）と目盛りのラベルを、前のフレームで 1 度描いている

送りが GPU に届いたか、ワーカーの読みが終わったかは、条件に入らない（決まり 2）。温まったフレームは確保しない。温まる前のフレームが確保してよいのは、決まり 1 のできごとで取る大きさと、決まり 3 で名を挙げた初めての費用だけである。同じ台本を 2 周流す計測（§9）では、2 周目のフレームは温まっている。

**決まり 1（大きさ）**: フレームの経路の構造は、それぞれ上限を名で挙げ、上限が分かったときに、その大きさを 1 度だけ取る。取った後は伸ばさず、縮めない（デバイスの喪失の後も）。上限までの要りでは確保しない。

| 構造 | 上限と出どころ | 取る時 | 大きさ |
| --- | --- | --- | --- |
| 点のページの場所の表（`PointPages` の 6 本: 鍵 24 B、最後に使ったフレーム 8 B、最後に手放した番号 8 B、点の数 4 B、持つ段 4 B、求めた段 4 B。1 つの場所 52 B）、手放した場所の並び（4 B）、ページの辞書（項目 32 B と桶 4 B）、バックエンドのページの配列（`D3D11ResidentMarkerPipeline` の 2 本、8 B ずつ） | キャッシュを使う計画が持つ（スナップショット、ブロック）の組ごとの、スナップショットのページの数の和。ページは写しの 65,536 点の並び（§5.5.2 の「ページ」）なので、n 点のスナップショットは ⌈n ÷ 65,536⌉ ページ。計画が組を手放すとき（スナップショットの入れ替えと、部分の数が変わってブロックが変わるとき）は、その組のページを手放す（今の `Forget` と同じ形）。そのため、表は上限を超えない（Issue #711 の PR #717 の問いへの決定 1、2026-12-05） | 計画が組を持つとき（スナップショットを取り込むとき、§8.2 の 1。ブロックが変わったときも）。バックエンドの配列は、その後の最初の送りで表と同じ長さにする | 1e9 点のスナップショット 1 つ（15,259 ページ）で、表 793,624 B、辞書 630,736 B（素数 17,519 の桶と項目）、手放した場所の並び 61,064 B、バックエンドの配列 244,192 B、合わせて 1,729,616 B（1.65 MiB） |
| 点のページの送りの並び（`PointPages` の送る予定、1 つ 12 B） | 読みの記録の数 5,120（§5.5.2 の「読みの記録」。送る予定の 1 つは、送るまで読みの記録を 1 つ持つ） | キャッシュが最初にページを求められたとき（ステージングと読みの記録と一緒に、§5.5.2） | 61,464 B |
| 常駐キャッシュのプールの配列（形式ごとに、場所の鍵 2 本と、最後に使ったフレーム、最後に手放した番号。1 つの場所 96 B）と、場所の辞書（ラスタのタイル、`float32` の形式は密度の面も） | 形式ごとに 960 場所。予算に入る面は ⌊268,435,456 B ÷ 266,256 B⌋ = 1,008 で、64 面のページに切り下げると 15 ページ（§5.2 の「場所」） | キャッシュを作るとき | 配列は形式ごとに 92,256 B（24 B × 4 + 960 × 96 B）。辞書は 960 項目（素数 1,103）で、密度の面の辞書は 48,584 B（項目 40 B）。ラスタのタイルの辞書は項目 56 B として 66,232 B（計算した値） |
| 常駐キャッシュの面の送りの並び（1 つ 12 B） | 1 フレームに置く面の数。送りの枠では ⌊4,194,304 B ÷ 266,256 B⌋ = 15、送りの枠のないヘッドレスでは予算の 1,008 | キャッシュを作るとき（1,008） | 12,120 B |
| バックエンドのテクスチャのページの並び（`D3D11ImagePipeline`、形式ごと） | 15 ページ（上のプールと同じ） | バックエンドを作るとき | ページ 15 個分 |
| 文字のキャッシュの表（`HashSet`） | 8,192 項目（§5.6 の「整形のキャッシュ」） | `TextEngine` を作るとき | 168,432 B（素数 8,419 の桶 33,704 B と項目 134,728 B） |

- 読みの記録（5,120 個）と辞書、ステージング（15,728,640 B）は、行 R3b2 からこの形である（§5.5.2 の「同時に読む数とステージング」）
- 場所の表は、上限を取った後は伸びない。組を手放すときにその組のページを手放すので、求めが上限を超えることはなく、上限で断る道は要らない（Issue #711 の PR #717 の問いへの決定 1）
- 予算の判定（`PointBudget.Decide`）が、生の点の層を並べる最初のフレームに 48 B を確保する。場所は、`raw.Sort` に static のラムダを渡す最初の呼び出しまで確かめたが、何のオブジェクトかは確かめていない（Issue #711 の段の分け）。実装は、比べる関数を予算を作るときに 1 度作り（決まり 1）、数え直す。なお残れば、呼び出しまで下りて何かを確かめ、消すか決まり 3 に名を挙げる（Issue #700）

**決まり 2（ビューで決まる要り）**: 記録は、送りが届いたかによらない。まだ GPU にない点のページ（行 R3b2、Issue #528）、密度の面、ラスタのタイルは、どれも場所を −1 にした記録として入れ、何も描かない（§5.1）。同じビューの記録の数は、届く前も後も同じになる。暫定の印は今までどおり立て、ホストへ描き直しを頼む（§8.2）。決まり 1 の表と決まり 3 の配列の要りは、ビューだけで決まる。

**決まり 3（名を挙げた初めての費用）**: 上限が大きすぎて先に取れない構造は、1 つあたりの大きさと一緒にここに名を挙げる。伸びるのは、それまでより多くを要るビューかラベルを初めて描くときだけで、伸びるときは 2 倍にする。決まり 2 があるので、前に描いたビューでは伸びない。

| 構造 | 1 つの大きさ | 上限 | 伸びる時 |
| --- | --- | --- | --- |
| 文字のキャッシュの項目 | 568 B | 8,192 個（4,653,056 B、4.44 MiB） | 初めて整形する文字列ごとに 1 つ作る。目盛りを選ぶ途中で測るだけで、描かない候補のラベルも含む（Issue #835 の決定 22）。8,192 個の後は最も古く使った項目を使い回し、確保しない（§5.6） |
| 常駐の点の記録（`RenderList` の `ResidentMarkerRun`） | 104 B | 見える範囲は、見えるセルの点の範囲をブロックの境まで広げたもので、ページの終わりで切れる（§5.5.2 の「見えるブロックだけを描く」）。記録の数は、画面にかかるセルの数と、かかるページの数の和以下である。セルは層の合計で 131,072 個まで、1e9 点は 15,259 ページなので、146,331 個（15,218,424 B、14.5 MiB） | それまでより多くの記録を要るビューを初めて描くとき |
| 画像の記録（`RenderList` の `ImageInstance` 96 B と、ページと切り抜きの組 40 B） | 136 B | 見える密度の部分（セルごと。セルは層の合計で 131,072 個まで）と、ラスタの見えるタイル（1,920 × 1,080 のパネルの 1 層で 160 以下、§5.5.3 の「image」） | 同じ |
| 3 成分の線の記録（`RenderList` の `Segment3DRecord` と `Piece3DRecord`。どちらも 32 B）と、線の記録（`Polyline3DRecord`、1 本に 1 つ） | 32 B | 小さい道の層の行の数（1 層 131,072 以下、§13.2）。丸でない線は、結合と端の部品がこれに加わる | それまでより多くの線分を描くビュー（面で切れる線分の数は向きで変わる） |
| 3 成分の印の記録（`RenderList` の `Marker3DRecord` 24 B と、呼び出しごとの `Marker3DCall`） | 24 B | 小さい道の層の行の数 | それまでより多くの印を描くビュー |
| 3D の長い線を記録する仕事の作業域（`LineJobs3D`、§13.2 の「行 K1」） | 約 330 KB | プールのスレッドの数 + 描くスレッドの数 | スレッドが初めてその仕事を取るフレーム |
| 命令の並び（`RenderList` の `RenderCommand`） | 8 B | 記録の数の和 | 同じ |
| バックエンドの段（`TextEngine` の `DrawStep`） | 48 B | 命令の数ほど | 同じ |
| ヘッドレスの面のステージング（`ResidencyCache`） | 266,256 B | 予算の 1,008 面。窓のフレームは `FrameUpload`（4,194,304 B）の大きさのまま伸びない | ヘッドレスの 1 回の描画が、それまでより多くの面を置くとき |
| 同じステージングの、1 周目に数える確保の上限 | — | 1,008 面は 1,008 × 266,256 B = 268,386,048 B を要る。ステージングは 4 MiB から 2 倍ずつ伸びるので、最後の配列は 268,435,456 B（256 MiB）になる。伸びるたびに配列を作り直すので、1 周目に数える確保は 8・16・32・64・128・256 MiB の 6 本の和 528,482,304 B と、配列の頭 6 × 24 B で、528,482,448 B まで（PR #717 のレビュー） | 同じ |
| 目盛りの候補の配列（`TickAxis` の 7 本）と、ラベルの文字の置き場 | 1 つの目盛り 72 B、1 文字 2 B | 1 回の候補の目盛りの数と文字の数。`ExtendedTicks` の上限 4,096 の目盛りを先に取ると、1 本の軸で 294,912 B になるので、先に取らず、ここに名を挙げて伸びを許す（Issue #711 の PR #717 の問いへの決定 2、2026-12-05） | それまでより多くの目盛りか文字を持つ候補を初めて測るとき |

- この 2 つの表は、Issue #711 の段の分けで伸びた構造と、表を書くときに読んだ構造である。`src/` のほかの伸びる構造（段の分けは Core と D3D11 の `Array.Resize` を 54 か所数えた）は、実装の PR が、どれも 3 つの決まりのどれかに入れて、この節の表に足す（§10 の R3b1 の行の、1 周目の確保の試験が、表にない伸びを見つける）

**段の分け**（Issue #711 の 2 つ目のコメント。参照機、NativeAOT の Release、1,920 × 1,080。UI のスレッドで段の前後と、Core と D3D11 の `Array.Resize` と辞書・`HashSet`・`List` の追加の前後のバイトを数えた。タグ `r3b1-stage-split-spike`（`4f89299`）と `r3b1-stage-split-spike-e7e9017`（`8ef5e33`））

- Issue #608 の場面（1e9 点・一様・`zoom`・`Auto`、記録のコミット `e7e9017`）: 6 フレームの 105,720 B は、場所の表と辞書とバックエンドの配列の伸び（151・256・272 フレーム目）、命令の並びとバックエンドの段の 512 への伸び（275 フレーム目）、密度の面の辞書の 197 への伸び（315 フレーム目）、手放した場所の並びの最初の 40 B（333 フレーム目）と、ラベルの項目 22 個だった。169 フレーム目の 182,064 B は、文字のキャッシュの表が 4,049 から 8,419 に伸びた 168,432 B と、項目 24 個だった
- Issue #700 の場面（4.4e7 点の `autobudget`、`zoom` と `jump`）: 初めて密度を描くフレームの 4,904 B は、画像の記録の伸び（3,360 B）、密度の面の辞書と面の送りの並びの伸び（1,496 B）、予算の判定の 48 B だった。7,144〜53,272 B の 8 フレームは、ページの辞書、場所の表とバックエンドの配列、常駐の点の記録（53,272 B = 24 B + 512 × 104 B）、命令の並びとバックエンドの段、目盛りの候補の配列、文字のキャッシュの表の伸びだった
- `main` の `367cde4` の同じ 1e9 点の場面は、2 周目の 570 フレーム目にも 35,008 B を確保した（場所の表 6 本が 256 から 512 に伸びた 26,768 B と、バックエンドの配列の 8,240 B）。1 周目の同じ表示では、常駐のページが 256 を超えなかった。届いたページの数で表が伸びる形（Issue #580 と同じ）で、決まり 1 で表を先に取れば出ない。1 周目と 2 周目で常駐のページの数が違う理由は分けていない。実装が数え直すときに分ける（Issue #580）

## 9. 性能目標と計測

目標の値は要件定義書 §5 にあり、値は同じ節の参照機で測る。計測は次の 3 つで行う。

- **カーネル**（`benchmarks/HyperPlot.Benchmarks`、BenchmarkDotNet）: チャンクの統計と LOD の構築の速さ（GB/s）、区間の min / max の問い合わせ、M4 の抽出（画素列あたり）、タイル索引の構築、ヒットテスト。カーネルの計測は、そのカーネルを作る行が足す。行 B1 は統計・LOD・区間の問い合わせ・M4 の分を作る
- **データの経路**（`benchmarks/HyperPlot.DataPath`、NativeAOT、GPU を使わない）: カーネルを 1 つずつでなく、ワーカーとメモリマップを通した 1e9 点の場面を測る。Y は `float` のメモリマップの列、X は `UniformColumn` で、要件 P-1 の等間隔時系列と同じである（X が `Column<TX>` なら、X の統計がそろうまで境界ごとに要素の二分探索が X のページも読み、場面の意味が変わる。§5.5.1）。ワーカーのスレッドはコアに固定せず OS に任せる。利用者のアプリと同じ置かれ方で測るためで、参照機では一部のワーカーが E コアに乗る。その揺れは、交互に繰り返す回数で見る（`.cursor/rules/bench.mdc`）。行 B1 で作る場面は次の 3 つで、その後に行 C3a と行 C3b の場面が続く
  - **構築**: 1e9 点の `float` のメモリマップの列のピラミッドを、`BuildPyramid` から `Completion` まで作る速さ（GB/s、要件 P-2）。ワーカーは 8 本と、`Shared` の既定の数（論理プロセッサの数 − 1）の両方で測る。ファイルがページキャッシュにある場合とない場合の両方を測る
  - **暫定が替わるまで**: 構築を始めてから、16.7 ms ごとのフレームを模して M4 を 1,920 列で抽出し続け、結果の `IsProvisional` が偽になるまでの時間（§3.3）。全体の表示と、列の中ほどの 1% を拡大した表示で測る。拡大した表示は、見えているチャンクが要求で先に作られるので、全体の構築より早く替わるはずである
  - **冷えた 1 フレーム**: ページキャッシュに載る前のファイルを開き、`BuildPyramid` の直後に 1 回目の M4（1,920 列、全体の表示）にかかる時間。ピラミッドもチャンクの統計もまだないので、M4 は列の境界の要素だけを生データから読み、約 2W のページをディスクから読む（§5.5.1）。ワーカーの構築が同じディスクを読むのと並ぶので、比べるために、同じ要素を `Column<T>.GetValue` で読むだけの時間も、ワーカーなしで測る。この読み方は、構築の後にページがキャッシュから追い出されたとき M4 が生データを読む分と同じで、§5.5.1 の「水準 1 のバケットに first / last を持つ案」はこの値で判断した（却下）
  - **空間タイル索引（行 C3a、Issue #401 の決定 7、要件 P-15）**: 1e9 点の `float` の x と y（どちらもメモリマップの列、変換なし、範囲は既定）の索引を作る。条件は上の「構築」と同じで、ワーカーは 8 本と `Shared` の既定の数、ファイルがページキャッシュにある場合とない場合を測る。データは種を決めた 2 種類で、一様な分布と、外れ値のある塊の分布である（生成器の式と種は記録のファイルに書く）。NativeAOT、3 回。main に索引はないので、比べるのは要件の値（P-5・P-8）と §3.4 の計算である。記録は `docs/benchmarks/c3a-spatial-index.md`。計測の間、`watch-machine.ps1` が、CPU の性能、空きメモリ、場面とほかのプロセスが使った CPU 時間を 5 秒ごとに書く。構築の時間は、同じ機械のほかのプロセスが使う CPU と一緒に動くので、周ごとの差はこの記録と並べて読む
    - 構築の時間: `BuildSpatialIndex` から `Completion` までの全体と、段ごと（確保、範囲、数え上げの走査ごと、表、書き込み）。粗いスナップショットの公開までの時間も測る。要件 P-15 の値は、この最初の計測から決めた（一様 75 秒、塊 180 秒、粗いスナップショット 10 秒。`docs/adr/0001-spatial-index-build-time.md`）
    - 仕事の長さ: 走査の 1 つの単位の時間の中央値と p99 を、1 チャンクのピラミッドの構築（762 µs）と比べ、`RowsPerUnit` を 2^20 以下の 2 の冪から決める。単位に分けない仕事（確保、粗い公開、走査ごとのカウンタの足し合わせ、表、確定の公開）の時間を段ごとに測る。確保の仕事は、Linux で glibc が代わりの手順で確保するとき（`fallocate` のないファイルシステム）の時間も測り、測ったファイルシステムを記録に書く。`Dispose` の待ちと確保の手順は、P-15 の値と同じ ADR で決めた（`RowsPerUnit` は 16,384。`Dispose` は待つ前に構築を止める。`fallocate` のないファイルシステムの確保は 1 MB ずつ）。書き込みを始めた直後の `Dispose` の時間と、写しのページに初めて書く時間（`touch` の場面）も測る
    - メモリ: 写しと表の大きさの、元データ（8 GB）に対する割合。表が `MaxTableRows` に届いたか、上限で止まった葉の数とその点の数。`TableShare` はこの結果で 0.02 のままにした（表は元データの 0.14 % と 0.28 %）
    - 問い合わせ: シードつきの 1,000 か所で、`Count`（全体の表示と 1% を拡大した表示の矩形、1,920 × 1,080 でセルが 1 画素ほどになる水準）、`GetCells`（カーソルの半径にかかる葉。1,024 セルの枠に書く）とその葉の先頭の `LeafCapacity` 点までの `ReadPoints` の p50 と p99。半径にかかる葉を引いて点を読むまでの時間を、要件 P-5（p99 で 1 ms 以下）と比べる。確保は 0 B。結果: 一様な分布は p99 で 0.08 ms 以下で、P-5 の内である。塊の分布は、カーソルが塊の中心にあると半径に中央値 7,378〜54,241 個の葉がかかる。計測の場面は枠に入った最初の 1,024 の葉だけを読んだ（読んだ点は中央値 185 万〜190 万、最大 358 万）。その分だけで p99 が 10〜19 ms で、届かない。半径にかかる葉を全部読む時間は、これより長い（Issue #473）。探し方は、ヒットテストを索引につなぐ行 R3c が、試作（Issue #496）の計測で最良優先の探しに決めた。P-5 の判定は、行 R3c の実装の計測で測る（§6.3 の「散布の索引の道」、§3.4 の「行 R3a より後で決めること」、下の「散布のヒットテストと選択」）
    - 構築中の問い合わせ: 構築の間、16.7 ms ごとに `Acquire`・`Count`・`Release` を呼ぶ時間（空・粗い・確定のスナップショット）
  - **密度タイル（行 C3b、Issue #401 の決定 7・12）**: 行 C3a と同じ 2 種類のデータと条件で、確定のスナップショットの公開から密度タイルが付くまでを測る。比べるのは要件 P-8 の 10 % と §3.4 の計算である。記録は `docs/benchmarks/c3b-density-tiles.md`
    - 構築の時間: 全体と、1 つの仕事（1 つのタイルの 1 つの象限）の時間の中央値と p99
    - メモリ: タイルの数、水準ごとの幅、密度タイルの大きさと、表との合計の元データに対する割合。一様な分布は §3.4 の計算（1,365 個、95,027,200 B）と比べる。上限で止めた水準があるかも記録する。止めた水準があれば、その水準が実際の幅なら 10 % に収まったかも記録する（見積もりの幅は実際より広いことがある）
    - `DensitySplit`: 2^17・2^18・2^19 で構築の時間とメモリの割合を測り、値を決める。結果: 2^18 のまま。密度タイルが付くまでは一様 3.2〜4.6 秒、塊 4.7〜5.9 秒で、要件 P-15 に 10 秒を足した（`docs/adr/0002-density-tiles.md`）。計測は 1 周で止めた（記録の「条件」）
    - 問い合わせ: `TryGetTile` の p50 と p99。確保は 0 B
  - **要素の索引（行 R3e3、Issue #504 の決定 19）**: `elements` の場面。シードから作った rect・bar・segment・縦の rule の配列（bar は 1 要素 8 バイト、ほかは 16 バイト）で、構築の全体と段ごとの時間を 4 回続けて測り、1 回目を除く。目標は、要件 P-2 と同じ 1e8 要素で元の列 1 GB/s である。続けて、(0.37, 0.53) を中心に両軸・x だけ・y だけを 2^0〜2^20 倍に拡大した画面で、上限と正確な数の問い合わせの時間と、訪れたセルと調べた要素の数を測る
  - **要素の密度（行 R3e3、要件 P-3）**: `benchmarks/HyperPlot.E2E` の `elements` の場面。NativeAOT、1,920 × 1,080、ヘッドレス。1e7 と 1e8 の要素（rect・segment・bar・rule・errorbar、数の色）で、プロットを渡してから最初の絵と確定の絵が出るまでの時間、画面 1 つの絵をワーカーが作る時間、画面を替えてから確定するまでの時間、カーソルの移動・パン・拡大のフレームの CPU 時間と GPU 時間の和の p95 と確保を測る。`steps` を指定すると、要素を描くフレームの CPU 時間を段（選択・記録・転送と描画命令・フレームを閉じる）に分け、塗る画素の量を GPU 時間と並べて書く。記録は `docs/benchmarks/r3e3-element-density.md`
  - **塗る画素（行 R3e5、要件 P-3）**: `benchmarks/HyperPlot.E2E` の `rect-fill` の場面。NativeAOT、1,920 × 1,080、ヘッドレス。矩形・全高の棒・全幅の横長の矩形・errorbar を、数と 1 つの大きさを別々に変えて描き、GPU 時間（p50・p95）、CPU 時間、確保、GPU のクロックと性能の段（0.2 秒ごと）、他のプロセスのコア数を書く。`pan` を足すと毎フレーム記録し直す。`step` は、小さい層で GPU をいちばん低いクロックに落としてから重い層に替え、替えた後のフレームを 1 つずつ書く。塗る画素の重み（§5.5.3 の「塗る画素と記録の時間」）はこの場面で決めた。拡大の台本は `elements`、polar の弧は `segment-colors` の場面を使う。記録は `docs/benchmarks/r3e5-painted-pixels.md`
  - **CPU の配分（行 S4、要件 N-12、Issue #421）**: 全論理プロセッサで空回りして、1 秒ごとに回った数を書く競合プロセス（通常の優先度）と、1e9 点の一様な分布の索引の構築（ワーカー 8 本、ページキャッシュに載ったファイル、構築のプロセスの優先度は通常）を並べて測った。測ったのは、競合の速さ（構築の間の 1 秒あたりの回数の、構築のないときに対する割合）、構築の時間と使ったコアの数、構築中の 16.7 ms ごとの `Acquire`・`Count`・`Release` の時間、別のスレッドから 2 秒ごとに呼ぶ `GC.Collect()` の時間である。記録は `docs/benchmarks/s4-yield.md`。場面のコード（`burn` と `yield`）は、休む方式の実装と一緒にブランチ `feat/421-yield`（コミット `2c83dc7`、タグ `s4-yield-measurement`）にあり、main には入れていない
- **追記（行 C4a、要件 P-7、Issue #835 の決定 17〜22）**: `benchmarks/HyperPlot.E2E` の `append` の場面。NativeAOT、1,920 × 1,080、ヘッドレス。`float` の y の line を 16 本描き、別のスレッドが 1 本あたり毎秒 625,000 行（合計 1e7 点/秒）を足す。x は等間隔の列と、保存した `double` の列（等間隔でない時刻）の 2 つ。ビューのない全体表示の追従を、60 秒ずつ流す。直近の 10 秒の幅を追い、y を窓に合わせる表示（行 C4b）も、同じ条件で流す。リングバッファは行 C4c で足す。記録は `docs/benchmarks/c4a-append.md`
  - 遅れ: `Commit` が戻った時刻から、その行を初めて含むフレームの Present が戻った時刻まで。p95 が 2 フレーム（33.3 ms）以内なら合格で、最大も記録する。GPU がそのフレームを終えた時刻までも並べる
  - フレーム（決定 21）: 1 フレームの CPU 時間と GPU 時間の和（フレームごとに対にする、P-4 の場面と同じ）の p95 が 16.7 ms 以内で、飛ばした tick が 0 なら合格。飛ばした tick は、エンジンが描かずに返した tick と、次の tick の時刻を過ぎてから始まった tick の和で数える。フレームの間隔は、混んだ機械でループのスレッドが起きる時刻の揺れを含むので、記録だけする。暫定のフレームの数も記録する
  - 確保: 新しい文字列を測らなかったフレームと、測ったフレームに分ける。前者は 0 バイト。後者は、描かない候補のラベルを測っただけのフレームも含み、新しい文字列 1 つにつき 568 B（§8.5 の決まり 3 の、文字のキャッシュの項目）だけを認める（要件 P-9、決定 19・22）
  - 追記の側: 追記（写しと集計）に使った時間を、1 コアに対する割合で出す。10 % 以内が仮の目標（決定 20）。描画と分けた計測は `benchmarks/HyperPlot.DataPath` の `append` で、1 回の追記の行数を 100・1,000・10,000 に変える
  - point の層の遅れ: 1e6 行の point の層に同じ速さで追記し、絵が替わる間隔と、`Commit` から絵に入るまでの時間を記録する。合否はない（決定 4）
  - 結果（`docs/benchmarks/c4a-append.md`）: 合格。ほかのプロセスが約 5 コアを使う機械で、遅れの p95 は 23.5〜24.4 ms、CPU 時間と GPU 時間の和の p95 は 14.9〜15.2 ms、飛ばした tick は 0、追記のスレッドは 1 コアの 3.7〜4.1 %。新しい文字列を測らないフレームのうち 3,480 に 2 つが 56 B を確保した。描くスレッドが `M4Batch.Wait` のロックで初めて眠って待つときに、ランタイムがイベントを作る分で、計画を作ってから 1 層に多くて 1 回である（追記の道の確保ではなく、Issue #141 で直す）
- **散布の生の点（行 R3a、要件 P-4、Issue #431）**: `benchmarks/HyperPlot.E2E` の `points` の場面。NativeAOT、1,920 × 1,080、ヘッドレス。1e7 点の `float` の x と y（一様な分布と、外れ値のある塊の分布。`HyperPlot.DataPath` の `generate-points` と同じ種）を 1 つの point の層で描き、全体からの拡大とパンの台本を 1,200 フレーム以上流す。直径 2 と 6 DIP、不透明とアルファ 0.6。記録は `docs/benchmarks/r3a-points.md`
  - **実装の最初に測ったもの**: 整数の位置の頂点シェーダ（決定 30）で、1e7 点の GPU 時間は試作の値より増えていない（§5.5.2 の「整数の形」、Issue #438）
  - 目盛りの基準: 常駐のセル（32,768 点以下）のままにした（§5.5.2 の「限界」）
  - フレーム: CPU 時間（ビューを動かして `RenderFrame` が戻るまで）と GPU 時間の、p50・p95・p99・最大。確保は 0 B。CPU 時間は全体で p95 が 1.2 ms 以下だったので、段には分けていない
  - **P-4 の判定**（Issue #431 の決定 27、オーナーの決定）: 1 フレームの CPU 時間と GPU 時間の和が、p95 で 16.7 ms 以下（60 fps）。全部のページが常駐した後のフレームで見る。フレームは 16.7 ms の間隔で流し（続けて流すと GPU のクロックが上がり、GPU 時間が短く出る。§5.5.2 の試作）、GPU のクロックを並べて書く（`.cursor/rules/bench.mdc`）。試作の GPU 時間は最大 12.6 ms だったので、CPU に残るのは約 4 ms である
  - **結果**（Issue #438）: 一様な 1e7 点は直径 2 DIP と 6 DIP で 8.5〜13.9 ms、中央の塊の直径 2 DIP は 9.1 ms、拡大の台本は 10.4〜16.1 ms で、収まる。点が重なる全体表示は収まらない（中央の塊の直径 6 DIP は 18.2 ms、不透明は GPU 時間だけで 19.2 ms。8 カテゴリの直径 6 DIP は 17.5〜17.6 ms）。ページの中の点を並べ替える前は、一様の直径 6 DIP も 16.7〜18.0 ms だった（§5.5.2 の「ページの中の並び」）。収まらない場面は行 R3b に送る（オーナーの決定、2026-11-13。行 R3b を分けた後は行 R3b2、Issue #462）: 重なりの多い画面を密度に切り替えるかを、そこで決める
  - 最初の表示まで: 仕様を渡してから、索引が `Full` になるまでと、全部のページが常駐するまでの時間とフレームの数。結果は、1 つの部分で 0.64〜1.02 秒（40 フレーム前後）、8 カテゴリで 0.89〜0.93 秒、64 カテゴリで 1.49 秒。写しがページキャッシュにない場合（メモリマップの列）の読み出しの時間は、行 R3b2 の試作で測った（1e9 点で 1 ページ 2.46〜17.70 ms。読み出しはワーカーに移す。下の「重なりと予算（行 R3b2）」）
  - 精度: 常駐の点の画像を、同じ点を全部倍精度で写した画像と比べた差（0.5 画素より大きくずれた点がないこと）。x と y を同じだけ拡大した画面、x だけを深く拡大した画面（y は全体のまま、x を 14 万倍と 1,000 万倍）、外れ値のある塊の分布で塊を拡大して見える点が 131,072 を超える画面で比べる。セルの広がりが 2^31 画素になる拡大まで測る
  - CPU の道: 131,072 点の層の 1 フレームの CPU 時間と GPU 時間、ヒットテストの p99（要件 P-5 の 1 ms と比べる）
  - 分けた層: 1e7 点を 8 つと 64 のカテゴリに分けた層と、6 パネル × 8 カテゴリに分けた層の、索引の構築の時間、メモリ（集めた列、写し、スナップショットの固定の分、構築の間のカウンタ）、常駐のバイト数、フレームの時間
- **密度と切り替え（行 R3b1、Issue #462）**: 行 R3a と同じ条件（NativeAOT、1,920 × 1,080、フレームの間隔 16.7 ms、参照機、GPU のクロックを記録）で測り、`docs/benchmarks/r3b1-density.md` に記録する
  - 要件 P-3: 1e9 点（float32 x, y、メモリマップ）の一様な分布と、外れ値のある塊の分布で、密度の全体表示から拡大とパンの台本（行 R3a と同じ形で、全体から 1e-4 の幅まで）。1 フレームの CPU 時間と GPU 時間の和の p95 を 16 ms と比べる。1 つのバックエンドを複数の計画が分け合うときは、P-4 と同じく tick の和（tick の CPU 時間と、その tick の全部のフレームの GPU 時間の和）の p95 で判定する（Issue #758 の決定 1、Issue #759 の決定 3）。密度タイルの送り（1 フレームの枚数とバイト数）と、常駐するまでのフレームの数も
  - 切り替え: 1e8 点の層で、しきい値をまたいで拡大する台本の、切り替えの前後 10 フレームの CPU 時間と GPU 時間。入れ替わりの回数（0.8 倍の幅が効いていること）
  - 粗い密度: 1e9 点の仕様を渡してから、粗い密度が描かれるまでの時間（要件 P-15 の「10 秒以内」と比べる）と、密度タイルで描かれるまでの時間
  - 分けた層: 1e8 点を 8 カテゴリに分けた層の密度の全体表示の GPU 時間
  - 確保: どの場面も定常で 0 B
  - 確保の決まり（Issue #711、§8.5）: 行 R3b1 の実装は、次の 4 つの場面を NativeAOT で流し、確保したフレームを段と伸びた構造に分けて記録する（Issue #711 の段の分けと同じ数え方）。Issue #528 と #580 の場面（1e8 点・一様・`switch`、600 フレーム。1e9 点・一様・`zoom`・`Auto`）では、2 周目（最後の 300 フレーム）が 0 B であること。Issue #608 の場面（1e9 点・一様・`zoom`・`Auto`）と Issue #700 の場面（4.4e7 点の `autobudget` の `zoom` と `jump`）では、1 周目の確保したフレームのバイトが、§8.5 の決まり 1 のできごとで取る大きさと、決まり 3 で名を挙げた伸び（1 つあたりの大きさ × 伸びた数）の和にちょうど等しく、どの段にも入らないバイトが 0 B であること。2 周目も 0 B であること。`main` の `367cde4` の 1e9 点の場面の 2 周目の 35,008 B（§8.5 の「段の分け」）が出ないことも、同じ記録で確かめる
  - 結果（Issue #485、`docs/benchmarks/r3b1-density.md`）: 1e9 点の拡大して戻る台本を密度で描いたフレームは、CPU 時間と GPU 時間の和の p95 が一様な分布で 2.64〜3.64 ms、塊の分布で 2.46〜3.70 ms（3 回ずつ、GPU は P8 の 210 MHz）で、要件 P-3 の 16 ms に収まる。粗い密度は 14 回とも 3.21〜8.34 秒で 10 秒以内。ほかのプロセスが 2 コア以下の回の確定の公開は一様 48.61〜68.35 秒・塊 147.80〜152.20 秒。その後に密度タイルが付くまでは、どの回も 2.91〜6.34 秒。1e8 点の切り替えは 1 周に 2 回で、同じ表示を行きは密度、帰りは生の点で描いた（0.8 倍の帯が効いている）。生の点から密度に戻る前の、画面内に 1e7 点近くを描く生の点のフレームは、GPU が低いクロックの段（P8・P5）にいて GPU 時間が 16.7 ms を超え（最大 37.9 ms）、行 R3b2 に送った。8 カテゴリに分けた 1e8 点の全体表示の GPU 時間は p50 3.3〜3.7 ms・p95 4.9〜5.1 ms。分けた層の粗い密度は、部分の索引を 1 つずつ作るので、前の部分の確定の公開を待つ（1e8 点の塊で 7.6〜8.0 秒）。確保は、密度だけの場面は台本の 2 周目から 0 B で、生の点に切り替わる場面は 2 周目にも 22,552 B を確保した。E2E の場面は、行 R3b1 の受け入れの「定常で 0 B」をまだ満たしていない。Issue #528 を行 R3b1 の残りとし、#528 を閉じるまで行は `in-progress` のままにする（オーナーの決定、2026-11-14、Issue #485 の決定 3）。場面は GPU 時間を 2 フレーム後ろのフレームに置いていた（Issue #528 で直す）
- **重なりと予算（行 R3b2、Issue #472）**: 値を決めた計測は試作（ブランチ `spike/r3b2-split`）のもので、条件と値は §5.5.2 の「試作の計測（行 R3b2）」に、もとの表は Issue #472 のコメントにある。試作は JIT の Release で、同じ機械でほかのセッションの試験とビルドが動く中で測った。行 R3b2 の実装は、行 R3a と同じ条件（NativeAOT、1,920 × 1,080、フレームの間隔 16.7 ms、参照機、GPU のクロックを記録）で次を測り直し、`docs/benchmarks/r3b2-overlap-budget.md` に記録する。どの実行にも、ほかのプロセスが使ったコアの数と、時間の取れたフレームの数（600 フレームのうち n）を並べる。比べるのは要件 P-4 の値と、行 R3a・R3f・R3b1 の記録の同じ場面である
  - 道: 1e7 点・8 部分の全体表示を、ページを丸ごと描く形と見えるブロックだけを描く形で交互に測り、描画の回数と GPU 時間が同じことを確かめる（差があれば、道を 2 つに分ける。Issue #472 の決定 D2）。64 部分（ブロック 512）を拡大した画面も測る。1 ページの描画は多くて 64 回で、1e7 点では最悪で約 9,800 回（1e7 点 ÷ 512 点 ÷ 2）になり、試作では測っていない。描画の回数と、フレームの CPU 時間と GPU 時間を、要件 P-4 と比べる。結果（1 本目、Issue #577、`docs/benchmarks/r3b2-overlap-budget.md`）: 全体表示の描画の回数は 2 つの形で同じ（160 回）で、GPU 時間の p50 の比は 0.98〜1.01 だったので、道は 1 つのままにする。64 部分の拡大は、描画が最大 384 回、p95 の和が 11.19〜11.81 ms だった
  - 要件 P-4: 1 部分・8 部分・64 部分の一様な 1e7 点、6 つの形に分けた層（一様と中央の塊。行 R3f から送られた場面）、拡大した分けた層（1.6e8 点の中央 1/16、8 部分）の、CPU 時間と GPU 時間の和の p95。結果（1 本目、Issue #577、同じ記録）: 1e7 点の 8 つの場面（1・8・64 部分の全体表示と拡大の台本、6 つの形の一様と中央の塊）は、どの回も 9.24〜16.04 ms で 16.7 ms 以下だった（ほかのプロセスが 0.7〜13.0 コアを使う機械で）。拡大した分けた層（1.6e8 点）は、常駐の予算を超えるので、製品の今の形では生の点で描けない。この場面は 7 本目で、`Points`（段 1/2 に間引く）と `Auto`（密度）で測った。p95 の和は `Points` で 7.86〜7.93 ms、`Auto` で 7.33〜7.44 ms だった（`docs/benchmarks/r3b2-overlap-budget.md` の「7 本目」の「拡大した分けた層」。Issue #472 の 2026-11-21 の「設計が言い残している点」の 8）。7 本目（Issue #697、同じ記録）で 8 場面をこの行の製品で測り直すと、生の点を描く 7 場面は p95 の和が 8.51〜12.53 ms、6 つの形の中央の塊は予測時間で密度に替わり 4.27〜4.42 ms だった（ほかのプロセスが 2.3〜6.9 コアを使う機械で、3 巡）
  - 低いクロックのフレーム（行 R3b1 から送られたもの。Issue #472 の 2026-11-14 の決定、問い 8）: 1e8 点の一様な分布を `Auto` で拡大して戻る台本（`docs/benchmarks/r3b1-density.md` と同じ台本）を、見えるブロックだけを描く形で測り直す。行 R3b1 の記録では、生の点から密度に戻る前の、画面内に 1e7 点近くを描くフレームが、GPU の低いクロックの段（P8・P5、標本で 210〜465 MHz）で 16.7 ms を超えた（最大 37.9 ms、1e9 点で 39.0 ms）。超える分を、クロックの段の分と、描く点の数の分に分けて記録する。行 R3b2 の完了の条件である。結果（7 本目、Issue #697、`docs/benchmarks/r3b2-overlap-budget.md` の「7 本目」）: 3 回とも、16.7 ms を超えたのは、いちばん深い表示から戻る拡大の、密度に戻る前の 5〜9 フレーム（600 フレームのうち 6〜15）で、どれも GPU が P8（210〜240 MHz）にいた。描く点は 2,293,760〜7,733,248 点、$\hat{T}$ は 2.70〜7.89 ms、GPU 時間は 16.73〜39.11 ms である。同じビューを 2.5 秒保つと 2.70〜7.64 ms で描けるので、超える分は全部クロックの分（10.8〜32.8 ms）で、描く点の分は 0 である。深い表示のあいだ生の点の GPU 時間は p50 0.37〜1.03 ms で、GPU は P8 まで下がる。生の点のフレームの CPU 時間と GPU 時間の和の p95 は 7.00〜10.11 ms で、要件 P-4 に入る
  - セルの上限: セルの合計が 131,072 を超える索引（上の段のセルで止まる）で、深く拡大した画面の点のずれ（倍精度で写した位置との差）と、描く点の数（画面の中の点に対する比）と GPU 時間。結果（4 本目、Issue #603、`docs/benchmarks/r3b2-overlap-budget.md` の「4 本目」）: 2e8 点のハローのある塊（上限なしで 186,039 個、上限で 125,464 個）で、点のずれは最大 0.0003 px（上限なしは 0.0001 px）、描く点は芯の画面で同じ（画面の中の点の 1.98〜14.27 倍）、芯の近くの 1 点だけの画面で 32,768 から 65,536 に増えた。GPU 時間は上限ありとなしで同じ大きさ（p50 1.5〜4.6 ms、GPU は P8）
  - 記録の前の走査（2 本目、Issue #600）: 走査の CPU 時間を、1e7 点の一様と中央の塊、1 部分と 8 部分、全体表示と拡大の台本で、1e9 点（常駐のセル 65,536 個）の拡大の台本で測り、生の点のフレームの切り替えの判定の段を `main` の同じ段（行 R3b1 の画面内の点の数の判定）と交互に比べる。結果（`docs/benchmarks/r3b2-overlap-budget.md`、NativeAOT、ほかのプロセスが 0.4〜2.9 コアを使う機械で。1 回だけ 11.5 コア）: 1e7 点の走査は p50 0.010〜0.039 ms、最大 0.14 ms 以下。1e9 点は生の点のフレームで p50 0.158 ms・最大 0.343 ms、密度のフレームで p50 0.249 ms・最大 0.682 ms。段は `main` の p50 0.006 ms（1 部分）と 0.018 ms（8 部分）から 0.014〜0.015 ms と 0.034〜0.036 ms になり、記録だけのフレームの CPU 時間の p50 は、続けて流した組の比で 1.02〜1.12 倍だった。全体表示を密度で描くようになった中央の塊の 1 部分では、拡大して初めて生の点で描くフレームが、そこで要るページを送るので、描くフレームの CPU 時間が 4.6〜5.9 ms になる（記録だけのフレームでは長くならないので、長いのはバックエンドがページを送る分である。`main` は全体表示を生の点で描くので、同じ送りを最初の表示の 31 フレームで済ませてから台本に入る）
    - 3 本目で走査の形を決めるときの候補（PR #602 のレビュー、2026-11-22）: 今の走査は、`Density` でない層の部分なら、密度で描くフレームでも、タイルが付いたフレームでも、常駐のセルを全部、毎フレーム歩く（1e9 点で 65,536 セル、上の p50 0.158〜0.249 ms）。見積もりが要るのはタイルがまだないときだけなので、見積もりを見えるセルの走査から分けて、タイルがないときだけ求める形がありうる。今の形は記録の本数を増やさないので、3 本目の計測を見て決める。3 本目の計測（Issue #624、`docs/benchmarks/r3b2-overlap-budget.md` の「3 本目」の「走査の形」）で、タイルのないときだけ見積もる形と今の形の差は、回の揺れより小さかった（1e7 点で 0.028〜0.069 ms 対 0.032〜0.068 ms、1e9 点で 1.28〜1.29 ms 対 1.23〜1.28 ms。1e9 点の時間のほとんどは 4 本目のセルの表）。今の形のままにし、分岐を増やさない（オーナーの決定、2026-11-27、Issue #624 の Decision）
  - 切り替えの式: 予測時間の式の係数（1.95、5.46、0.0612、べき 0.40）と境目（14.1 ms）は、試作（Issue #552）が RTX 3060 Ti と JIT のビルドで決めた値だった（§5.5.2 の「試作の計測（`Auto` の切り替えの式）」）。実装は、掃引 8 の 41 場面を NativeAOT のビルドで、製品の道（`Draw` を `Points` にして生の点で描く）で 3 巡測り直し、係数を当てはめ直して、境目を置き直す。境目は、製品が使う桁の係数で計算した「16.7 ms に入らない場面の予測の最小」以下で、入らない場面と巡で分かれた場面がすべて密度になる値にする（試作の値では、最小が 14.138 ms、生の点のままの場面の最大が 14.033 ms で、境目は 14.1 ms）。試作の値と並べて記録し、§5.5.2 の式と境目を、測り直した値に書き換える。場面ごとに、製品が読む最大のビン（タイルの最大）と、タイルが付く前の常駐のセルからの見積もりを並べ、見積もりを入れた予測時間も記録する。試作が測っていない場面のうち、大きさの不ぞろいな部分（たとえば点の 9 割が 1 つの部分にある 6 部分）と、12 DIP を超える印（16 DIP）、5e6 点より少ない点（2.5e6 点）を 1 場面ずつ足し、式の予測と比べる
    - 結果（3 本目、Issue #624、`docs/benchmarks/r3b2-overlap-budget.md` の「3 本目」）: 製品の NativeAOT のビルドで 44 場面を 3 巡（132 回、ほかのプロセスが 1.5〜15.9 コアを使う機械で）測り、係数は 1.56、6.11、0.0690、べき 0.37 になった（試作は 1.95、5.46、0.0612、0.40）。書いた桁の係数で、入らない場面と分かれた場面の予測の最小は 14.117 ms（`d4-s6.5`）で、境目は 14.1 ms のままである。生の点のままの場面の最大は 13.773 ms（`d4-s7`）。入らない 12 場面と分かれた 1 場面はどれも密度に、入る 28 場面のうち 10 場面も密度になる。族を 1 つ抜いた予測の誤差は全体で 1.52 ms（RMS）、足した 3 場面は、入らない 2 場面が密度、入る 1 場面が生の点になる。見積もりはタイルの最大の 0.26〜0.91 倍で、見積もりでは `d4-s6.5`（入らない）を含む 4 場面が境目を下回る。場面ごとの値は §5.5.2 の「製品の計測（`Auto` の切り替えの式）」にある
  - 切り替えの動き: 中央の塊の 1 部分の全体表示（`d6-s10`）が密度に切り替わり、一様（`d6-uniform`）が生の点のままであること。6 色に分けた塊（`d6-s10-p6`）は、3 本目の係数で予測が 14.42 ms になり（試作の係数では 14.03 ms）、密度に切り替わる（Issue #624）。予測時間が境目をまたぐ拡大の台本で、切り替えの前後 10 フレームの時間と、入れ替わりの回数（0.8 倍の帯が効いていること）
    - 結果（8 本目、Issue #697、`docs/benchmarks/r3b2-overlap-budget.md` の「8 本目」。σ 10 の塊の 1e7 点の拡大の台本を 3 回）: 600 フレームのうち描き方が替わるのは 4 回（1 周 2 回）で、3 回とも同じフレームだった。密度へは一辺 46.93（$\hat{T}$ 13.815 → 14.108 ms）で替わり、生の点へは一辺 31.25 で戻る（画面内の点の数の上限が 8,000,000 を下回ったフレーム）。そのあいだは 0.8 倍の帯が効いていて、1 周に 2 回より多く替わらない
    - CPU 時間は替わる前後とも 0.35〜1.17 ms で、替わるフレームに山はない
    - 生の点に戻った後の 12 か所のうち 9 か所で、同じ点を描くフレームが 11.40〜39.02 ms に長くなった。そのうち 2 か所はクロックの段（P3 と P5）で説明できるが、7 か所はクロックの標本が P0 のままで、原因を分けていない（Issue #727）。判定は測った GPU 時間を読まないので、この長いフレームは切り替えに関わらない
  - 水準の境の前後の予測時間（Issue #552 の 2026-11-21 の決定）: 中央の塊の層を、行 R3b1 が選ぶ水準が替わる拡大率をまたいで拡大する台本で、境の前後のフレームの最大のビン、予測時間、$\rho$ を 4 倍にした予測時間、測った GPU 時間を並べる。最大のビンの飛びが 1〜4 倍に収まること、境の近くでビューを 1 フレームごとに行き来させても描き方が入れ替わらないことを確かめる。結果（水準の境、7 本目、Issue #697、`docs/benchmarks/r3b2-overlap-budget.md` の「7 本目」）: σ 10 の 1e7 点と σ 7 の 5e6 点の中央の塊を、全体から 1/16 まで拡大すると、ρ が 1.5 倍以上替わる境は 1 か所ずつで、飛びは 1.54 倍と 1.69 倍だった。境の前後の $\hat{T}$ は 5.0〜9.2 ms で、境で拡大率を揺らした 300 フレームの入れ替わりは 0 回である。パンで濃いタイルが画面の端に出入りするときの最大のビンの飛びも、同じ形で記録する。結果（端のタイル、7 本目、Issue #697、同じ記録）: 画面の外（ビューの幅の 9.3 % 先）に 1e6 点の σ 0.05 の塊を置いた 1e7 点の層は、塊を含むタイルが右の端にかかると、点の数はほとんど変わらずに ρ が 3.390 から 67,934.7 点/px（20,041 倍）に飛び、$\hat{T}$ が 3.822 ms から 32.570 ms になって密度に替わり、タイルが出ると戻る。その位置でビューを揺らすと、300 フレームで 31 回替わった。中央の塊（σ 10）の層は、峰のタイルがどのフレームでも画面にかかって ρ が変わらず、帯で入れ替わらない（300 フレームで 1 回）。取り方は Issue #572 で決めた（次の項目）
  - 画面の中の最大のビン（Issue #572 の 2026-11-30 の決定）: 画面の外の濃い塊のタイルが画面の端に出入りするパンの場面（行 R3b2 の 7 本目の端のタイルの場面、1e7 点、6 DIP、`Auto`）で、塊のタイルが端にかかる位置でビューを揺らした 300 フレームの入れ替わりを、直す前のビルドと交互に NativeAOT で測る。記録の前の走査の時間（端のタイルのブロックの最大を読む分）も並べる。結果（`docs/benchmarks/r3b2-rho-in-view.md`、ほかのプロセスが平均 0.80〜1.11 コアを使う機械で、3 回ずつ交互）: 塊のタイルが端にかかる位置（右の端 75.0）で揺らした入れ替わりは 31 回から 1 回（揺らし始めの 1 回だけで、密度のフレームは 0）になり、密度に替わるのは塊そのものが画面に入るフレーム（右の端 79.667 → 80.000）になった。その位置で揺らすと、直した後も 31 回替わる（§5.5.2 の「画面の端」）。走査の p50 は 0.0330〜0.0351 ms から 0.0396〜0.0433 ms（点の塊）、0.0234〜0.0239 ms から 0.0266〜0.0272 ms（中央の塊）。要件 P-3 の台本（1e9 点、`Auto`、行 R3b1 の `zoom`）は、`Auto` が替わるフレームも描く点も、直す前と同じだった。生の点のフレームの CPU 時間と GPU 時間の和の p95 は、B と H を交互に 4 回ずつ流して、直す前が 11.36〜14.09 ms、直した後が 10.68〜14.44 ms だった。回ごとの違いは、密度に戻る前の拡大の山で GPU のクロック（P8 の 210〜315 MHz から 1,665 MHz）が上がるフレームの違いから来る。同じクロックで描いた同じフレームの GPU 時間の差は 5 % 以内だった。クロックがどのフレームで上がるかと、平均の差（0.57 ms、回の間の幅より小さい）がビルドによるかは分けていない（同じ記録の「交互の測り直し」）
  - 拡大した画面の予測時間: 予測時間の点の数は画面内の点の数の上限で、拡大した画面では、実際に描く点が画面の中の 1.59 倍までありうる（見えるブロックの分。§5.5.2 の「見えるブロックだけを描く」）。1.6e8 点の中央 1/16 を見る画面（8 部分と 1 部分）で、予測時間と測った GPU 時間を比べ、差を、描いた点の数と並べて記録する。結果（7 本目、Issue #697、同じ記録）: 1 部分では、$\hat{T}$ 13.54 ms（画面内の点の上限 10,320,130）に対して、同じ画面を `Points` で描いた GPU 時間は 13.13〜13.20 ms（描いた点は 13,664,256）だった。`Auto` では点の上限が 1e7 を超えて密度になる。8 部分では要るバイト（320,077,824 B）が予算を超え、`Points` は段 1/2 に間引き（GPU 6.57〜6.62 ms）、`Auto` は密度になる（$\hat{T}$ は 11.24 ms）。どの形も CPU 時間と GPU 時間の p95 の和は 16.7 ms に入る（4.68〜14.68 ms）
  - 不透明な層: 41 場面はどれも不透明度 0.6 である。不透明度 1.0 の場面を足し（`d6-s10` と `d6-uniform` の不透明度だけを変えた 2 場面）、同じ場面の不透明度 0.6 の時間と、式の予測と比べる
    - 結果（8 本目、Issue #697、同じ記録。4 巡、偶数の巡は逆の順）: 不透明度 1.0 の GPU 時間の p50 は、同じ巡の 0.6 より 1.09〜1.11 倍長い（`d6-s10` で +1.70〜+2.01 ms、`d6-uniform` で +0.96〜+1.04 ms）。層の記録（描画 153 回、1e7 点）と道は同じで、違うのは印の色のアルファだけである
    - 式には不透明度の項がないので、1.0 では `d6-s10` が予測（18.77 ms）より 1.47〜1.76 ms 長く、`d6-uniform` が予測（12.17 ms）より 0.35〜0.44 ms 短い。どちらの場面も描き方は変わらない（`d6-s10` は密度で、`d6-uniform` は生の点のまま p95 の和 12.76〜13.34 ms）。増える分が GPU のどこから来るかは分けていない（Issue #728）
  - `Points` の割合 f（行 R3b2 の実装の 6 本目の PR。Issue #567 の 2026-11-21 の決定）: 試作（§5.5.2 の「試作の計測（`Points` の割合 f）」）は、1/16 刻みの段と段のない形を、JIT のビルド、1 DIP、33.4 ms の周期、フレームのスレッドの読みで測った。設計の形（等比の段と帯）は測っていない。6 本目の PR は、次を NativeAOT のビルドで測り、段の比（2）と帯（0.8 倍）と最も小さい段（1/512）を、測った値で決め直す。§5.5.2 の値も、その値に書き換える
    - 段と帯: 試作の場面（一様な 4.4e7 点、1 部分、全体表示とパン）を、等比の段（比 2 と、比 √2）で測り、常駐のバイト（残りの予算のどれだけを使うか）、パンの 1 方向の送り、パンの後に暫定の印が消えるまでのフレームの数を、試作の 1/16 刻みの値（308〜363 MiB、51〜55 フレーム）と並べる。比 2 と比 √2 の比べは、6 本目の PR の記録に書く（比 2 は残りの予算の半分までを使わないことがあるため。§5.5.2 の「段」）。f が段の境の近くで揺れる台本（境をまたいで 1 フレームごとに行き来する）で、帯のある形とない形の送り直しの量を比べる。結果（6 本目、Issue #674、`docs/benchmarks/r3b2-overlap-budget.md` の「6 本目」。NativeAOT、ほかのプロセスが 3.0〜14.0 コアを使う参照機で、交互に 3 回ずつ）: 全体表示の常駐は、比 2 も比 √2 も段 1/2 で 264,000,000 B（予算の 98.3 %）。辺の 0.6 のパンでは、比 2 は送り 0 B・暫定 0 フレーム、比 √2 は 866〜927 MiB・405〜425 フレーム（外へ動かす向きは 139〜188 MiB を送って 32〜55 フレームで印が消え、戻る向きは 274〜289 MiB を送って 105 フレームの中で消えない）。辺の 0.8 の深いパンでは、比 2 は 849〜861 MiB・358〜367 フレーム（外へは 139〜152 MiB、18〜29 フレーム。戻りは 282〜290 MiB で、6 回のうち 5 回は 105 フレームの中で消えない）、比 √2 は 929〜945 MiB・403〜408 フレーム。試作の 1/16 刻みは 1 方向 308〜363 MiB、51〜57 フレームだった。戻る向きが遅いのは、読みの場所が 10 個で、段 1/2 のページでは 1 フレームの枠の半分しか使えないためである（§5.5.2 の「6 本目の実装」の限界。バイトで数える形は Issue #682）。帯は、1/2 の境をまたいで揺れる f（4.5e7 点）で、帯 0.8 が暫定 0 フレーム、帯なしが 600 フレームのうち 300 フレームだった。比 2 と帯 0.8 のままにする。新しい段の時間（4.4e7 点、記録して描かないフレーム）: f と段の決めと、描いた最も小さい段を求める段は、どちらも p50 0.1 µs。記録の p50 は `main`（入る 341 ページを描き、331 ページを断られる）の 0.073〜0.100 ms に対して 0.079〜0.084 ms（672 ページを段 1/2 で描く）、フレームの p50 は 0.386〜0.458 ms と 0.393〜0.566 ms で、確保はどちらも 0 B
    - 読みをバイトで数える形（Issue #682）: 6 本目の深いパン（一様な 4.4e7 点、辺の 0.8、比 2、帯 0.8）の戻る向きの、印が消えるまでのフレーム数と、要件 §5 の 1e9 点の全体表示（段 1/64、見える 15,259 ページ）のページが埋まるまでのフレーム数を、`main`（10 個の読みの場所）と交互に 3 回ずつ測り、`BeginFrame` が読みの記録をなめる時間も並べる。結果（`docs/benchmarks/r3b2-overlap-budget.md` の「読みをバイトで数える（Issue #682）」。NativeAOT、ほかのプロセスが 3.98〜13.80 コアを使う参照機で）: 戻る向きは、この PR が 6 回とも 55〜87 フレームで印が消え（送り 303.8〜424.1 MiB）、`main` は 6 回のうち 5 回が 105 フレームの中で消えなかった（1 回は 102 フレーム）。段 1/2 のページの送りは、`main` が 3,932,160 B と 0 B を 1 フレームおきに繰り返し、この PR は 3,932,160 B を続けて送る。1e9 点の全体表示は、`main` が見積もりどおり 3,052 フレーム（63.65〜76.60 秒、1 フレーム 61,435 B）、この PR が 183〜226 フレーム（5.82〜6.05 秒、1 フレーム平均 0.83〜1.02 MB。ワーカーの読みの速さで決まり、その間このプロセスは 9.0〜9.8 コアを使う）で埋まった。`BeginFrame` は、読みのない止まったフレームで p50 0.5 µs（`main` は 0.2〜0.3 µs）。5,120 個を毎フレームなめる形では 42.5〜53.2 µs だったので、最後に使っている記録までなめる形にした（§5.5.2 の「読みの記録」）。15,259 ページを描くフレームの CPU 時間は、どちらも約 32 ms で、この PR は変えていない（7 本目で測る）。結果（7 本目、Issue #697、同じ記録）: そのフレームは GPU 時間（p50 31.83〜32.11 ms）で決まり、CPU 時間の 24.0〜26.4 ms は前のフレームを `Flush` の中で待つ時間で、記録だけのフレームは 2.92〜4.56 ms である。同じ 15,625,000 点を 239 ページで描くと GPU 時間は 20.12〜20.50 ms で、差の 11.3〜12.0 ms は描画の回数（1 回あたり 0.75〜0.80 µs）の分である。埋める間、フレームのスレッドの仕事（GPU を待つ時間を除く）は p95 21.40〜23.53 ms で、埋まった後（8.43〜10.54 ms）より長い（読み終えたページを受け取る記録と、送る描画の段）。その間このプロセスは 9.60〜9.79 コアを使う。取り下げた読みは 0 だった
    - `Auto` の層が予算を超えたとき: `Auto` の層は先頭を使わないので、予算を超えてから密度に替わるまでの 1 フレームか数フレームの間、全部の点が要る。その間の送りが 1 フレーム 4 MiB の枠（`FrameUpload`）に収まるかと、その間のフレームの確保を確かめる。結果（7 本目、Issue #697、同じ記録。予算の条件だけで替わる一様な 4.4e7 点の層を、中央 1/16 から全体表示へ一度に、または 120 フレームの拡大で動かす）: 4 回とも、予算を超えたフレームで密度に替わり、その間のフレームは 0 だった。超える前の 1 フレームの送りは最大 3,993,840 B で枠に入る。替わったフレームの確保は 4,904 B（初めて密度を描くフレーム）
    - 印の大きさと周期: 直径 6 DIP の層と、16.7 ms の周期。予算いっぱいの約 2.2e7 点は、試作では 1 DIP でも 16.7 ms に入らなかった（GPU p50 15.77 ms、p95 20.30 ms、1 回だけ）。`Points` の層が予算いっぱいを描くときの時間を、要件 P-4 の値と並べて記録する。結果（7 本目、Issue #697、同じ記録）: 一様な 4.4e7 点（段 1/2、2.2e7 点）の全体表示は、1 DIP で CPU 時間と GPU 時間の p95 の和が 17.85〜18.02 ms（16.7 ms を 1.2〜1.3 ms 超える）、6 DIP で GPU 時間の p50 が 33.24〜33.52 ms である。一様な点を 6 DIP の `Points` で描くと、1.2e7 点は p95 の和 14.20〜14.36 ms で入り、1.4e7 点は 17.31〜17.56 ms で超える（境は約 1.35e7 点）
    - ワーカーの読み: 4 本目の読み出しの上で、送っているフレームのフレームのスレッドの CPU 時間（試作は、フレームのスレッドが読んで p50 5.8〜7.4 ms）と、印が消えるまでのフレームの数。読んでいる間に段が変わった読みの数と、その後の送り直しの量
      - 段が変わった読みの結果（8 本目、Issue #697、同じ記録。読みを数える口を足した使い捨てのビルドで 3 回）: 読んでいる間に段が変わった読みは、どれも段が保っている段に戻ったもので、送らずに手放された（中央 1/16 への拡大と深いパンで 1 回 10 個、帯のない揺れで 5,980 個、遅いパンと帯 0.8 の揺れで 0 個）。古い段のまま送った読みと、向きが逆になって求め直した読みはどの回も 0 で、段が変わった読みの後の送り直しは 0 B である
    - 分けた層と複数の層: 8 部分の `Points` の層、2 つの `Points` の層（f が同じ値になること、合計が予算を超えないこと）、`Points` の層と密度で描く `Auto` の層が予算を分け合う場面（タイルのバイトで残りの予算が動く大きさ）、塊のデータ。結果（7 本目、Issue #697、同じ記録。4.4e7 点、1 DIP）: 8 部分の層はどの部分も f 0.5084 の段 1/2、2 つの層はどちらも f 0.2542 の段 1/4（合計 264,196,608 B）、密度の `Auto` の層の横の `Points` の層は、タイル 4,260,096 B を引いた残りで f 0.500332 の段 1/2、塊のデータは f 0.5084 の段 1/2 で、どれも暫定のフレームは 0、確保は 0 B だった。塊のデータは点のほとんどが画面の数画素に重なり、GPU 時間が 101.74〜102.20 ms になる（`Points` の層は密度に替えない）
    - f の動き方: 遅いパン（f が毎フレーム少しずつ変わり続ける）と、拡大で f が変わる場面の、送り直しの量と、印が立っているフレームの割合。結果（7 本目、Issue #697、同じ記録。4.4e7 点、1 DIP、3 回ずつ）: 辺の 0.6 を 300 フレームで動かす遅いパンでは、f は 0.508〜1.144 で段 1/2 の帯の中にあり、送り直しも暫定のフレームも 0 だった。中央 1/16 への拡大（300 フレームで行き、300 フレームで戻る）では、f が 4.064 まで上がって段が全部の点に替わり、476〜493 ページ（372.8〜376.1 MiB）を送り直し、600 フレームのうち 126（21 %）が暫定だった
    - 試作の説明のついていない 2 つの値（「先頭（1/16）」の 1 巡目の CPU 時間 42.2 ms の 1 フレームと、「丸ごと（予算の中）」の 2 巡目の GPU p95 45.36 ms）: 同じ形の値が出るかを記録し、出たらフレームごとの値から分ける。結果（7 本目、Issue #697、同じ記録）: 戻る向きのパンと遅いパンと拡大の 5,400 フレームで、CPU 時間の最大は 8.18 ms、止まった全体表示の GPU 時間の p95 は最大 16.48 ms で、同じ形の値は出なかった。「丸ごと（予算の中）」の形は製品にない
    - 確保: 段が変わるフレームと送り直しのフレームを含めて、定常で 0 B
  - 読み出し: 1e9 点の写しがページキャッシュにない場合とある場合の、ページを埋める間と、パンの間のフレームの CPU 時間（ワーカーで読む形。試作のフレームのスレッドの読みの値と比べる）。ページキャッシュにない回は、ある回との比が 1.5 以上のときだけ数える（`.cursor/rules/bench.mdc`）。ワーカーが読んでいる間の、フレームの M4 の抽出の時間（読みのないフレームと比べる）と、読みの途中で呼んだプールの `Dispose` が戻るまでの時間（1 ページの読みの最大。不変条件 7）も測る。結果（4 本目、Issue #603、`docs/benchmarks/r3b2-overlap-budget.md` の「4 本目」）: ページキャッシュにない回（3 回とも比 2.61〜4.28 で数える）のフレームの CPU 時間の p95 は、埋める間 3.89〜4.70 ms、パン 3.76〜5.14 ms、最大 6.59 ms で、16.7 ms を超えたフレームは 0 だった（試作の p95 は 22.9〜232.6 ms）。読んでいる間の M4 の抽出は、読みのないフレームと同じ大きさ（16 本の 1e9 点の系列で p50 6.1〜7.9 ms と 7.0〜7.9 ms）。読みの途中の `Dispose` は 0.68〜1.00 ms、冷えた 1 ページの読みは最大 19.09 ms
  - セルの表: 1e9 点の一様と塊で、ページが全部常駐した止まった視野の、セルの表だけの時間とバイト。結果（4 本目、同じ記録）: 一様 65,536 個・1,572,864 B で p50 1.12〜1.26 ms、塊 67,991 個・1,631,784 B で 0.66〜1.05 ms（表を書かないビルドとの差）
  - 予算が満ちたフレーム: `PointPages.Request` が場所を探さずに −1 を返す形の、直す前と後の `Record` の時間（一様な 1e9 点の全体表示の `Points` の層）。結果（5 本目、Issue #627、`docs/benchmarks/r3b2-overlap-budget.md` の「5 本目」）: フレームの CPU 時間の p50 は直す前の 5.001〜5.140 ms から 4.637〜4.922 ms、`Record` の p50 は 2.198〜2.277 ms から 1.672〜1.945 ms（2 巡、交互に 3 回ずつ、ほかのプロセスが 11.0〜15.7 コアを使う機械で）。探した求めは 1 フレーム 14,918 回から 0 回、確保は 0 B。製品の 4 本目までのコードには、試作の求めごとの場所の走査はもとからなく、減ったのは読みの場所の探しの分である（§5.5.2 の「予算が満ちたフレーム」）
  - 合計の条件（5 本目、Issue #627）: 150 MiB ずつ要る 2 つの `Auto` の層の全体表示で、要るバイトの大きい層（同じなら層の番号の小さい層）が密度に替わり、暫定の印が消えること。結果（同じ記録）: 13,107,200 点（200 ページ、157,286,400 B）ずつの一様な 2 層（1 DIP、`DensityThreshold` 2e7、予測時間 9.77〜9.78 ms）の全体表示で、3 回とも、層 0 が密度に替わり、層 1 は生の点のまま、暫定の印が 1.18〜1.30 秒で消えた。残った合計は 161,546,496 B（層 1 と、前のフレームで使った 16 枚のタイルの場所）
  - 変わらないプロットの印の付け直し（Issue #636）: 図の 1 つのプロットだけが毎フレーム記録し、ほかのプロットが変わらない場面の、記録して描かないフレームの CPU 時間を、印を付け直す形（この形）、直す前の形、毎フレーム記録し直す形で比べる。場面は、4 つのプロットの 4,000,000 点ずつの `Points` の層、4 つのプロットの 1e8 点の `Auto` の層（密度）、2 つのプロットの 1e9 点の `Auto` の層（密度）。結果（`docs/benchmarks/r3b2-overlap-budget.md` の「変わらないプロットの印の付け直し」、NativeAOT、ほかのプロセスが 2.0〜15.5 コアを使う機械で）: フレームの CPU 時間の p50 は、印を付け直す形が 0.256〜0.359・0.298〜0.360・1.399〜2.065 ms、直す前の形が 0.243〜0.313・0.279〜0.427・1.436〜2.302 ms で、差は回の間の幅より小さい。記録し直す形は 0.278〜0.401・0.529〜0.601・2.675〜4.172 ms で、1e9 点の変わらないプロット 1 つの走査と記録が 1 フレーム 1.17〜1.86 ms かかった。確保はどの回も 0 B
  - 重なる層の和（Issue #563、#650）: 8e6 点の `Auto` の層を 2 つ、1 つのパネルに重ねる（一様と一様、塊と塊、一様と塊。6 DIP、不透明度 0.6、全体表示）。試作（タグ `r3b2-two-layers-measurement`）は生の点で描き、層ごとの $\hat{T}$ の和（固定の項は 1 回）と測った GPU 時間の p50 を比べる。実装の後は、`Draw = Auto` で、`main` に同じ場面のコードを足したビルドと交互に測り、どの層が密度に替わるかと、GPU 時間を 16.7 ms と比べる。点の数の和が上限（既定の 1e7）を超える組では、点の数の和が先に替えるので、`DensityThreshold` を 2e7 にした一様の組で、時間の和だけで替わることも測る。結果（`docs/benchmarks/r3b2-overlap-budget.md` の「重なる層の和」）: 試作の和と測った p50 の差は −0.65〜+0.25 ms（ほかのプロセスが 15.4〜15.9 コアを使う機械で）。実装の後、一様の 2 層は、層 0 が密度に替わって GPU p50 8.356〜8.463 ms（`main` は 2 層とも生の点で 17.367〜17.851 ms）、閾値 2e7 で時間の和だけで替わっても 8.386〜8.458 ms（`main` は 17.570〜17.846 ms）だった。一様と塊は 2 層とも密度で 2.231〜2.247 ms（`main` は塊だけが密度で 8.340〜8.662 ms）、塊と塊はどちらのビルドも 2 層とも密度だった。4 巡ずつ、ほかのプロセスが 2.46〜7.50 コアを使う機械で、確保はどの回も 0 B。選ぶ段（`PointBudget.Decide`、パネルの和、予算、戻り）の時間は、一様の 2 層で p50 0.0024〜0.0025 ms・最大 0.027 ms、一様な 1e6 点の 8 層を 6 パネルに描く場面で p50 0.0054〜0.0062 ms・最大 0.071 ms だった（3 巡、NativeAOT。段の仕事は層とパネルの数に比例し、点の数によらない）
  - キャッシュを分け合う計画（Issue #664）: 1 つのハードウェアのバックエンドに 1,920 × 1,080 のエンジンを 1 つか 2 つ置き、それぞれ自分の 4,000,000 点の `Points` の層を 1 tick に順に描く場面（エンジン 0 の視野が毎 tick 動く形と、どれも動かない形）で、記録して描かない tick の CPU 時間を測る。1 つのエンジンは入れる前の `origin/main` と交互に、2 つのエンジンはこの形だけで測る。結果（`docs/benchmarks/r3b2-overlap-budget.md` の「キャッシュを分け合う計画」、NativeAOT、ほかのプロセスが 0.86〜1.62 コアを使う機械で）: 1 つのエンジンの tick の CPU 時間の p50 は、動く形で 0.189〜0.194 ms（`main` 0.189〜0.194 ms）、動かない形で 0.085〜0.087 ms（`main` 0.077〜0.086 ms）で、差は回の間の幅の中だった。前のリストを描く段（印の付け直し、持ち越し、決め）は p50 0.0035〜0.0038 ms、ほかの計画の値を足す決めは p50 0.0003〜0.0008 ms。2 つのエンジンの tick は、動く形で p50 0.219〜0.222 ms、動かない形で 0.113〜0.126 ms で、キャッシュのフレームは 600 tick に 600 進み、暫定の tick と確保はどの回も 0 だった。1 巡目の H の 2 回に 1 tick ずつ出た 2.1〜2.4 ms は、段ごとに分けて流し直した 15 回 9,000 tick（H と `main` を交互に）には出ず、どの回も最も遅い tick の時間の 61〜97 % は時間を測った段の外で、ガベージコレクションと確保は 0 だった
  - 1 つの GPU を分け合う計画（Issue #661）: §5.5.2 の「tick の時間の和」の計測の 5 つの場面（1 つの `D3D11Backend` の 2 つの `PlotEngine` が、それぞれ 8e6 点の層を 1 つ、1 tick に順に描く。一様と一様、σ 10 の塊と σ 10 の塊、一様と σ 10 の塊、σ 14 の塊と σ 14 の塊、一様とほぼ空。6 DIP、不透明度 0.6、全体表示を毎 tick 辺の 1/100 動かす、1,920 × 1,080、NativeAOT、3 巡）を、実装の後に `Draw = Auto` で測る。記録するのは、どちらのエンジンの層が密度に替わるか、tick の GPU 時間の p50 と 16.7 ms の比べ、選ぶ段（`PointBudget.Decide`）の時間、確保である。直す前の値は、Issue #661 の Result（`Draw = Points` で描いた tick の GPU 時間）である。`main` の 16.7 ms を超える tick は、Issue #675 が直るまで製品のフレームのタイマーで測れないので、交互に測るのは #675 の後に限る。結果（Issue #680、`docs/benchmarks/r3b2-overlap-budget.md` の「1 つの GPU を分け合う計画: tick の時間の和」、NativeAOT、`origin/main`（f2eff46）と交互に 3 巡、ほかのプロセスが 5.87〜15.13 コアを使う機械で。GPU 時間はフレームのタイマーの試験の差し込み口で全部のフレームを読み、どの回も 600 tick の全部を測れた）: 一様と一様は、`main` で両方とも生の点のまま tick の GPU p50 が 18.03〜18.32 ms、この形で後に描くエンジン 1 の層が 600 tick ずっと密度になり 8.55〜8.86 ms。σ 14 の塊と σ 14 の塊は、`main` 23.44〜24.03 ms、この形でエンジン 1 の層が密度になり 11.80〜12.00 ms。どちらも 16.7 ms を下回った。ほかの 3 場面は描き方が `main` と同じで（σ 10 の塊は両方とも単独で密度、一様と σ 10 の塊は σ 10 の層だけが単独で密度、一様とほぼ空は両方とも生の点）、時間の差は回の間の幅の中だった。図の 2 つのプロットの場面（1 つのエンジンに 8e6 点の一様な層を持つプロットを横に 2 つ）も足した: `Draw = Points` の GPU p50 は 20.73〜21.11 ms で、固定の項を 1 回だけ数えた和 20.36 ms と +0.37〜+0.75 ms で合い、`Draw = Auto` では `main` の 20.74〜21.06 ms（両方とも生の点）が、プロット 0 の層が密度になって 10.15〜10.40 ms になった。選ぶ段（`PointBudget.Decide`）の p50 は 0.0014〜0.0038 ms（`main` 0.0012〜0.0037 ms）で、差は回の間の幅と同じ大きさだった。確保はどの回も 0 B
  - GPU の先行（行 R3b4、Issue #677）: Issue #677 の Result の場面を、実装の後に、入れる前の `main` と交互に測る。1 つの `D3D11Backend` に 1,920 × 1,080 のエンジンを 2 つ（σ 10 の塊を 1 つずつ）か 1 つ（σ 10 の塊の 1e7 点）置き、`Points` の層（6 DIP、不透明度 0.6）を、ビューを tick ごとに動かして、tick は 16.7 ms ごとに描く。GPU が詰まらない一様な 8e6 点の 1 つのエンジンと、WPF と同じ形の道（外のフレームの中で `RenderFrame` と `D3D11SharedSurface.Present`、1e7 点）も測る。ウォームアップ 120 tick の後に、2 つのエンジンは 600 tick、1 つは 1,200 tick、3 巡、NativeAOT の Release で測る。エンジンは tick の印を渡して描く（行 R3b4。印のない `RenderFrame` は飛ばさない、§8.4）。記録するのは、ビューを置いてからそのビューを描いた最初のフレームが GPU で終わるまでの遅れの p50 と p95（行 R3b2 の計測はタイマーの組を場面が約 1 ms ごとに読んで見た。行 R3b4 の実装（Issue #704）からは、場面が描いたフレームを閉じるたびに置くフェンスのイベントで見て、問い合わせは読まない。§8.4 の「終わっていないフレームの数え方」）、そのとき先に閉じていたフレームの数、エンジンごとの描いた tick と飛ばした tick の数、tick の CPU 時間と `Flush` の中の待ち、`FramesInFlight` を読む時間、GPU のフレームの時間、確保である。直す前と試作の (c) の値は Issue #677 の Result（試作のブランチ `spike/677-gpu-lead` の b287609、タグ `r3b2-gpu-lead-spike`）。AMD と Intel の GPU での先行は、実装の Issue #686 で扱う（Issue #677 の決定）。この項目は行 R3b4 の計測で、飛ばした tick を描いた tick と分けて数えた（下の結果）。行 R3b2 の 7 本目の計測（PR #701）は、この実装を含まないビルドで行った。結果（Issue #686、`docs/benchmarks/r3b2-overlap-budget.md` の「GPU の先行」、NativeAOT、入れる前の `main`（01b4820）と M B B M の順に交互に 2 巡（1 巡目と 3 巡目。2 巡目は両方のビルドの tick の間隔が 26 ms になったので数えない）、ほかのプロセスが 1.35〜12.59 コアを使う機械で。遅れは、フレームの問い合わせの組をタイマーが読めた時刻で見た）: 遅れの p50 / p95 は、2 つのエンジンで 32.3〜33.3 / 49.6〜51.4 ms（`main` 879〜922 / 905〜953 ms）、1 つのエンジンで 29.8〜31.2 / 38.5〜40.2 ms（`main` 1,127〜1,209 / 1,226〜1,252 ms）、WPF と同じ形の道で 30.2〜31.3 / 39.0〜40.0 ms（`main` 611〜617 / 637〜646 ms）で、試作の (c) と同じくらいだった。先行は p50 1 フレーム、p95 2 フレーム以下（`main` 31〜63）。描いた数は同じ巡の `main` より 2 つのエンジンで 5.2〜6.5 %、1 つで 3.6〜4.3 %、WPF の形で 1.8〜3.3 % 少なく、2 つのエンジンの飛ばした tick は同じ数だった。tick の CPU 時間は p50 0.44〜1.17 ms、p95 2.68 ms 以下（`main` は 2 つのエンジンで p50 27〜28 ms）で、UI のスレッドは待たなかった。飛ばした `RenderFrame` は p50 0.006 ms 以下、p95 0.084 ms 以下。GPU が詰まらない一様な 8e6 点は、遅れ（p50 10.0 ms）・描いた数・tick の時間とも `main` と同じで、飛ばした tick は 0。GPU のフレームの時間はどの場面も `main` と同じで、確保はどの回も 0 B。AMD と Intel の GPU は、測れる機械がなく測っていない。まだ描いていないエンジンの最初のフレーム（PR #705 のオーナーの決定、2026-12-05）: 数が 2 で飛ばすと決めた tick に、640 × 360 の線の新しいエンジンを 8・32・64 個続けて作って最初のフレームを描いた（Release の JIT、1,920 × 1,080 の太い線の重いプロットのエンジンを飛ぶまで描いた後。Issue #686、2026-12-05）。WARP（重いフレームの GPU 時間 43 ms）では、どの回も 1 つ目のエンジンの最初のフレームが 72.4〜74.5 ms かかり（作るのは 0.2〜0.3 ms）、その後の数は 0〜1 だった。WARP は CPU を 2 フレームより先に進ませず、1 つ目のフレームの送りの中で、終わっていない 2 つの重いフレームを待った。2 つ目からは GPU が追いついているので p50 2.9〜3.0 ms で、数は 3 を超えなかった。参照機（RTX 3060 Ti、重いフレームの GPU 時間 7.15 ms）では、64 個でも最初のフレームは p50 0.65〜1.01 ms、最大 5.4〜5.6 ms（どの回も 3 つ目、数が 5 のとき）で、数は 5 を超えなかった。この最大は、3 つ目のエンジンの最初のフレームが、バックエンドが共有する線分の記録の動的なバッファ（重いプロットが 4,063,677 件 × 20 B = 81,273,540 B に広げたもの）を `Map`（`D3D11_MAP_WRITE_DISCARD`）する所で待った時間である（PR #705 の追いの計測、2026-12-05。エンジンとバックエンドの呼び出しの前後に時刻の印を置いた使い捨ての計測で 9 回。呼び出しの場所まで印で分けたのは後の 3 回で、前の 6 回は `Map` のどれかまでしか分けていない）。その `Map` は 2.5〜5.2 ms かかり、いちばん古い重いフレームが GPU で終わった直後に戻った（その終わりを読んだのは `Map` の 0.2 ms 後）。2 つ目のエンジンの `Map` も 9 回のうち 6 回は 0.2〜2.4 ms 待ち、1 つ目のエンジンの `Map` は 0.11 ms を超えなかった。`Flush` は 0.03〜0.19 ms、数の読みは 0.01 ms 未満で、どちらも待っていない。捨てて書く `Map` では、GPU が前の中身を使い終わるまで、ドライバが別の領域を渡す（名前の付け替え）。大きなバッファの付け替えをいくつまで許すかはドライバの文書になく、分けられたのは「重い 2 フレームが前の中身を持つ間に、3 つ目の `Map` がいちばん古い重いフレームの終わりまで待つ」ところまでである。待ちは重いフレーム 1 つの GPU 時間（参照機で 7 ms）を超えない。ドライバの `Flush` の待ち（参照機でおよそ 64 回先の送り、§5.3 の「GPU の先行」）に新しいエンジンだけで届くのは、GPU がそれらを 1 つも終えないまま、1 つの tick に新しいエンジンがおよそ 31 個（1 つにつき送りが 2 回: 描画先を作るフレームと最初のフレーム）を超えて作られたときで、この計測の場面では起きなかった
  - 待つヘッドレスの `Render` の回（行 R3b4、Issue #694、Issue #742 の 2026-12-05 の決定 6）: NativeAOT の Release で、1e8 点の一様な分布の点の層を `Draw = Points` で全体表示し、1,920 × 1,080、既定の予算（256 MiB）で `HeadlessRenderer.Render` を 1 回描く時間を測る。比べるのは、断られた読みを求め直す実装のビルドと直す前の `main` で、交互に 3 巡測る。記録するのは、回の数と壁の時計の時間である。記録は行 R3b4 の記録 `docs/benchmarks/r3b4-shared-gpu.md` に書いた。層を `Points` にするのは、`Auto` が 1e7 点の上限で密度に替わり、ページを送らないので、#694 の計測にならないからである（Issue #742 の決定 9）。結果（Issue #694、同じ記録、NativeAOT、直す前の `main`（e31b1d2）と交互に 3 巡、ほかのプロセスが 1.99〜8.56 コアを使う機械で）: どちらのビルドも、層は段 1/8（`PointFraction` 0.125）で、1,526 ページ（150,000,000 B、同時に読むバイトの 19.07 倍）を送った。回は、直す前が 40 回、実装が 21 回だった。実装は、最初に求める回の後の 20 回で、10 ページ分を 1 回ずつ送った。`Render` の壁の時計の時間は、直す前が 451.2〜478.1 ms、実装が 327.7〜418.0 ms で、2 倍の差にはならなかった。読みの待ちの時間を足し上げた使い捨てのビルドで 3 巡測り直すと、壁の時計は直す前が 339.0〜486.8 ms、実装が 353.5〜470.8 ms で、両者の幅は重なった。読みを待った時間は 175.9〜209.8 ms と 186.5〜216.1 ms で同じだった。どちらのビルドも同じ 20 組の読みを待つからである。待ちの外の時間（記録と描画）は 163.1〜289.5 ms と 167.0〜254.7 ms で、直す前の 19 回多い回の分は、回の間の幅より小さかった。1e8 点では、回の数は半分になったが、`Render` の時間は測れるほどには変わらなかった。この結果で、回の上限の係数を 4 にした（§5.5.2 の「ヘッドレス」、決定 5）
  - 行を閉じる計測（行 R3b4、Issue #758）: 1 つの `D3D11Backend` を 2 つの計画が分け合う形で、要件 R-1（1 tick の送り）と行の限界の条件（§8.4 の「1 tick の送り」）、P-3、P-4、`FrameTick`（PR #737）の前後のキャッシュの共有の CPU 時間を、NativeAOT の Release で、ほかのプロセスのコアを記録して測る。P-3 は、P-4 と同じく tick の和（tick の CPU 時間と、その tick に描いたフレームの GPU 時間の和）の p95 で判定する（Issue #758 の決定 1、オーナー、2026-12-06）。結果（Issue #758、`docs/benchmarks/r3b4-shared-gpu.md` の「行を閉じる計測」。2026-12-06、ほかのプロセスのコアは表ごとに記録した）: R-1 は合格で、2 つの計画が 1 つのキャッシュに送る 1 tick のバイトは、6 回とも最大 3,932,160 B（3.75 MiB、5 ページ）で、上限 4,194,304 B（4 MiB）を超えた tick は 0 だった。行の限界の条件は起きず、後の計画は先の計画のパンの間に送りを受け、ジャンプから 28〜33 tick で暫定の印が消えた。P-4 は合格で、Issue #680 の 6 つの場面（印なしと印あり、3 巡ずつ）の tick の和の p95 は 4.30〜13.38 ms だった。キャッシュの共有の CPU 時間は、PR #737 の前と測れるほどには変わらなかった（`budget engines` の 4 つの場面で、巡ごとの tick の CPU の p50 の差は −0.097〜+0.035 ms で、巡の間の幅の内）。P-3 は不合格だった。1e9 点の一様な分布の拡大（`tick zoom`）で、2 つのフレームを足した tick の p95 は、6 回のうち 4 回が 16 ms を超えた（14.115〜17.970 ms）。エンジンごとのフレームの p95 は 5.834〜8.924 ms で収まり、塊の分布は tick の p95 が 7.744〜9.568 ms で合格した。不合格は Issue #759 にした
    - 見積もりの外れの原因（spike Issue #761、`docs/benchmarks/r3b4-p3-estimate.md`。製品のコードは `17030d0` のまま、場面はタグ `r3b4-p3-estimate-measurement`、2026-12-06、ほかのプロセスが 1.75〜6.89 コアを使う機械で）: 外れは GPU のクロックの分だった。拡大の台本の生の点のフレーム（`LastCount` が 1e6 以上）のうち、最も近いクロックの標本が P0 だった 229 フレームは、GPU 時間 / `LastTime` が最大 1.12 だった。遅いフレームの GPU 時間から逆に求めたクロック（144〜1,314 MHz）は、同じ時刻の `nvidia-smi` の値（210〜675 MHz、P5・P8）と合った。保った表示では、低いクロックの間の GPU 時間 × クロックが P0 の値と 1〜3 % 以内で合った。送ったバイトの係数は 0 と区別できず、点あたりの時間は暫定のフレームでも同じだった。遅いフレームのとき、ほかの計画の項 `LastOthersTime` は 0.005 ms 以下で、2 つの計画であることは外れに効いていない
    - P-3 の残り（Issue #759）は行 R3b5 に送った（Issue #759 の決定 4・5、オーナー、2026-12-06）。原因は 1 つの計画の時間の見積もりにあり、GPU とキャッシュを分け合う形の外にあるためである。ライブラリが、生の点のフレームの「測った GPU 時間 ÷ 見積もり」の比を追い、利用者の `GpuTimeScale` に掛けて使う。P-3 は OS が選んだ GPU のクロックのまま判定する（同じ Issue の決定 2）。設計は Issue #766
  - クロックを追う比（行 R3b5、Issue #766・#777・#787。値は spike Issue #767・#778・#783・#784 で測り、Issue #759 の決定 27 で決めた）: 1 つの `D3D11Backend` を 2 つの計画が分け合う 1e9 点の一様な分布の拡大の台本（`tick zoom`。上の行を閉じる計測と同じ台本）と、1 つのエンジンの同じ台本、spike #761 の保った表示の場面（`estimate`。拡大の台本の後、戻りの側の 5 つの表示を、最も深い表示に 240 tick、その表示に 300 tick、3 回ずつ保つ）を、比を追う形のビルドと、比を追わない今の `main`（安全な側）とで、交互に 3 巡測る。条件は spike #761 と同じである: 参照機（i5-13400F、RTX 3060 Ti）、電源の設定は既定でクロックを固定しない、NativeAOT の Release（win-x64）、層は `Auto`、1,920 × 1,080、16.7 ms ごとに tick の印を渡して描く、利用者の `GpuTimeScale` は 1、暖機の 120 tick の後に 600 tick を測る、ほかのプロセスのコアと `nvidia-smi` のクロック（25 ms ごと）を記録する。要件 P-3 は、OS が選んだ GPU のクロックのまま（Issue #759 の決定 2）、tick の和（tick の CPU 時間と、その tick の全部のフレームの GPU 時間の和）の p95 を 16 ms と比べて判定する（Issue #758 の決定 1、Issue #759 の決定 3）。記録するのは、tick の和の p95 と最大、拡大の台本 1 周あたりの生の点と密度の入れ替わりの回数、保った表示を生の点で描くか、比を追う段のフレームの CPU 時間、定常の確保である。比を取る見積もりの下限と、比を 1 に戻す速さは、spike #767 が候補の組をこの場面で測った（Issue #759 の決定 7）。測って決まらないときに取る安全な側は、下限なし（生の点のフレームをすべて取る）と、候補の中でいちばん遅い戻す速さで、安全な側も同じ場面で測る（決定 17）。フレームごとの比は、internal で読める比（決定 16）から記録する。spike #767 の 4 つの問いは、2 つの計画と 1 つのエンジンの両方で tick の和の p95 が 3 巡とも 16 ms 以下になる組があるか、その組の入れ替わりの回数が `main` の 1.5 倍以下か、P0 に上がった後の保った表示を `main` と同じく生の点で描くか、比を追う段の CPU 時間が 0.05 ms 以下で定常の確保が 0 B か、である。記録は `docs/benchmarks/r3b5-clock-scale.md` に書く
    - spike #767 の結果（2026-12-06、`docs/benchmarks/r3b5-clock-scale.md`、タグ `r3b5-clock-ratio-measurement`。ほかのプロセスが 2.00〜9.71 コアを使う機械で）: 問い 1・2・4 は Yes で、問い 3 が No だったので、どの組も条件を満たさなかった。本測定の 3 つの組（下限 4 ms・$h$ 1 s、下限 4 ms・$h$ 2 s、安全な側の下限 0 ms・$h$ 2 s）は、2 つの計画で tick の和の p95 が 3 回とも 16 ms 以下（9.89〜14.22 ms）で、同じ回の `main` は 3 回とも 16 ms を超えた（16.34〜17.72 ms）。入れ替わりは台本 1 周あたり 2.00〜3.00 回で、`main` の 2.00 回の 1.5 倍以下だった。段の CPU 時間は 1 フレームの p99 が 1.9〜5.6 µs で、確保は 0 B だった。保った表示 2〜4 では、`main` が保ちの終わりの 100 tick をすべて生の点で、P0 で描いたのに対し、どの組も主に密度で描き、P8 のまま密度と生の点を行き来した（§5.5.2 の「クロックを追う比」の「行き来」）。そこで決定 7 の戻し方を直した（Issue #759 の決定 18〜21、Issue #777）
    - 試しに戻す形の値（spike Issue #778）: 試す時間、次に試すまでの間の上限、比を取る下限、半分になる時間 $h$ を、spike #767 と同じ場面と条件で、今の `main` と交互に測って決める。4 つの問いは、生の点を描き続けると GPU が P8 から P0 に何 ms で上がるか（中央と p95。Issue #759 の決定 19）と、その p95 より長い試す時間の候補があるか、2 つの計画と 1 つの計画の両方で tick の和の p95 が 3 回とも 16 ms 以下になる組があるか、その組で保った表示 2〜4 の保ちの終わりの 100 tick を `main` と同じく生の点で、P0 で描くか、その組の入れ替わりが `main` の 1.5 倍以下で、段の CPU 時間が 0.05 ms 以下、段の確保が 0 B か、である。試す時間の間のフレームも tick の和に入れて判定する。試す時間に入るのは、保った表示で比が下がって戻るときだけでなく、拡大の台本の途中で表示が変わって生の点に戻るときもで（§5.5.2 の「試しに戻す」）、その試す時間のフレームも拡大の台本の tick の和に入る。安全な側（試さない形、下限 0 ms、$h$ 2 s）も同じ条件で測る
    - spike #778 の結果（2026-12-06〜07、`docs/benchmarks/r3b5-clock-probe.md`、タグ `r3b5-clock-probe-measurement`。ほかのプロセスが 1.24〜10.30 コアを使う機械で）: 問い 1・2・4 は Yes で、問い 3 が No だったので、どの組も条件を満たさなかった。P8 から生の点を描き続けると、GPU は中央 512 ms、p95 792 ms（最大 830 ms、46 エピソード）で P0 に上がった（試作を確定する前のビルドでは中央 575 ms、p95 795 ms、最大 859 ms、44 エピソード）。本測定の 3 つの組（下限 4 ms で、$h$ 1 s・試す時間 1 s、$h$ 2 s・1 s、$h$ 1 s・1.5 s。間の上限は 8 s）の tick の和の p95 は、2 つの計画で 9.33〜14.19 ms、1 つの計画で 6.25〜9.59 ms で、同じ回の `main` は 2 つの計画で 9.57・16.15・15.90 ms だった。入れ替わりは台本 1 周あたり 2.00〜3.00 回、段の CPU 時間は 1 フレームの p99 が 2.5〜6.3 µs で、確保は 0 B だった。試す時間の中で描いたフレームは、1 回の実行のフレームの 4.6〜10.8 % だった。下限 4 ms・$h$ 1 s・試す時間 1.5 s・上限 8 s は、保った表示 2 と 3 を 6 回とも保ちの終わりの 100 tick すべて生の点で、P0 で描いた。どの組も、保った表示 4（画面内の点の上の数 8.98e6）は密度で描いた。保ちに入った最初の P8 のフレームで比が上がって時間の条件で密度に替わり、点の数が戻りの帯（8e6）以上なので、比が 1 に戻っても戻らず、試しも始まらなかった。外れは 1 回の実行で 5 回以下で、絞り込みの上限 4 s と 8 s は同じ結果だった。そこで、時間の条件で替わった層は、戻りのときに点の数を上限そのものと比べる形にした（Issue #759 の決定 23）
    - spike #783 の結果（2026-12-07、`docs/benchmarks/r3b5-clock-band.md`、タグ `r3b5-clock-band-measurement`。ほかのプロセスが 0.85〜6.69 コアを使う機械で）: 決定 23 を足し、下限 4 ms・$h$ 1 s・試す時間 1.5 s・間の上限 8 s を、`main` と安全な側と交互に 3 巡測った。問い 1・2・4 は Yes で、問い 3 が No だった。tick の和の p95 は、2 つの計画で 8.82〜12.85 ms、1 つの計画で 4.76〜6.39 ms で、同じ回の `main` は 2 つの計画で 10.85・16.52・14.11 ms だった。入れ替わりは 2.00〜2.25 回、段の CPU 時間の p99 は 2.3〜5.9 µs で、確保は 0 B だった。保った表示 4 は、2 つの計画で 668/900、1 つの計画で 900/900 のフレームを生の点で描いた（spike #778 は 0/900）。拡大の台本では、点の数が 8e6〜1e7 のフレームで入れ替わった回は 0 で（台本が 1 tick でこの幅を飛び越える）、上限の際の行き来は測っていない。表示 2〜4 の保ちの終わりの 100 tick に、最も近い標本が P0 のまま密度で描いたフレームが 173 残った。そのうち 105（2 つの計画）は、P0 のまま 1〜2 フレームの GPU 時間が前後の 1.3〜3.7 倍に跳ねて比が上がったもの、68（1 つの計画）は、P3 で試しが外れた後の待ちの間に P0 に上がったものだった。そこで、比を、続けて比に入れた 2 フレームの比の小さいほうで上げる形にした（Issue #759 の決定 25）
    - spike #784 の結果（2026-12-07、`docs/benchmarks/r3b5-clock-min-rise.md`、タグ `r3b5-clock-min-rise-measurement`。ほかのプロセスが 1.64〜12.84 コアを使う機械で）: spike #783 の試作に決定 25 を足し、2 フレーム（k = 2）と 3 フレーム（k = 3）の小さいほうで上げる組を、ほかの値は spike #783 のまま、`main` と安全な側（この試作では k = 2 で上げた）と交互に 3 巡測った。問い 1・2・4 は Yes で、問い 3 が No だった。tick の和の p95 は、k = 2 が 2 つの計画で 11.04〜13.78 ms、1 つの計画で 5.36〜8.98 ms、k = 3 が 12.43〜13.48 ms と 7.61〜8.81 ms で、同じ回の `main` は 2 つの計画で 16.94・16.79・15.47 ms だった。入れ替わりは k = 2 で 2.00〜2.50 回、k = 3 で 2.00〜2.25 回、段の CPU 時間の p99 は 2.9〜6.7 µs で、確保は 0 B だった。1 フレームの跳ねでは、もう比が上がらなかった。P0 の標本で密度を描いたフレームは k = 2 で 177、k = 3 で 161 で、spike #783 の 173 から減ったとは言えなかった。残ったのは、クロックが上がった後の待ち（k = 2 で 47 フレーム）と、2 フレーム以上続けて遅かったフレームの後に替わったもの（k = 2 で 130 フレーム）で、後者は、クロックとメモリのクロックが変わらないまま GPU 時間が約 2 倍に段で上がった形（94 フレーム）と、P0 の名のままクロックが 930〜1,020 MHz に下がった形（36 フレーム）だった（§5.5.2 の「クロックを追う比」の「残る密度（制約）」）。クロックが本当に下がったときに比が上がるまでの遅い生の点のフレームは、1 つの計画で出来事 1 つあたり 1.0（spike #783）から k = 2 で 1.6、k = 3 で 2.4 に、2 つの計画で 0 から 0.8 と 1.3 に増えた
    - 値の決め（Issue #759 の決定 27、オーナー、2026-12-07）: 比を取る下限 4 ms、$h$ 1 s、試す時間 1.5 s、間の上限 8 s、2 フレームの小さいほうで上げる形、決定 23 で設計に進む（§5.5.2 の「クロックを追う比」の「値」）。要件 P-3 は、この組で、2 つの計画と 1 つの計画の 6 回とも tick の和の p95 が 16 ms 以下だった（spike #784）。問い 3 は「P0 で密度にするのは、遅いフレームが 2 フレーム以上続いたときだけ」と読む。spike #784 の P0 の密度は、クロックが上がった後の待ちのほかは、どれも 2 フレーム以上続いた遅いフレームの後に替わったもので、この読みを満たす。残る密度は §5.5.2 に制約として書いた。k = 3 と、GPU 時間の段の原因を分ける spike を先に挟む形は採らない
    - 実装の測り直し（2026-12-19、`docs/benchmarks/r3b5-clock-impl.md`。ほかのプロセスが 2.17〜13.05 コアを使う機械で）: 実装（決定 27 の値）を、spike #784 の k = 2 と同じ場面と条件で、今の `main` と交互に 3 巡測った。tick の和の p95 は、2 つの計画で 13.48〜14.93 ms、1 つの計画で 7.45〜8.34 ms で、6 回とも 16 ms 以下だった。同じ回の `main` は、2 つの計画で 17.03〜18.23 ms だった。入れ替わりは台本 1 周あたり 2.00〜2.50 回だった。表示 2〜4 の保ちの終わりの 100 tick に、P0 の標本で密度を描いたフレームは 0 だった（spike #784 の k = 2 は 177。ただし、spike #784 で密度に替わるもとになった、P0 のまま GPU 時間が続けて見積もりの 1.5 倍以上になる形は、この巡では起きなかった）。クロックが本当に下がったときに比が上がるまでの遅い生の点のフレームは、出来事 1 つあたり、1 つの計画で 1.96、2 つの計画で 0.96 だった（spike #784 の k = 2 は 1.6 と 0.8）。外れは拡大の台本の中だけで 1 回の実行に 1〜2 回、保ちでは 0 だった
  - 確保: どの場面も定常で 0 B。目盛りのラベルは先に整形しておく（§5.5.2 の「確保」）
- **大きさの不ぞろいな部分（行 R3b3、Issue #625）**: ブロックの規則を決めた計測は、試作（タグ `r3b3-block-share-spike`、コミット 42cb259）のものである。条件と値は §5.5.2 の「ブロック」の「部分の数でなく行の割合で決める理由」と、Issue #625 の Result にある
  - 実装の測り直し（Issue #625 の 3 回目の決定 3、2026-12-05）: 行 R3a と同じ条件（NativeAOT、1,920 × 1,080、フレームの間隔 16.7 ms、参照機、GPU のクロックとほかのプロセスのコアを記録）で、不ぞろいな 6 部分の場面（`d6-s10-p6-uneven`）を、実装のビルドと直す前の `main` で交互に 3 巡測る。同じ巡で、等しい 6 部分（`d6-s10-p6`）と 1 部分（`d6-s10`）を対照として測り、時間が変わらないことを確かめる（どちらもブロックの点の数が変わらない）。同じ形で、一様な 1e7 点（6 DIP）を 8 部分に分け、1 部分が行の 12.6 %、ほかの 7 部分が約 12.486 % ずつを持つ層を 1 場面測る。場面は行の数を整数で作る: 1 部分が 1,260,000 行、3 部分が 1,248,572 行、4 部分が 1,248,571 行で、和はちょうど 10,000,000 行である（1,260,000 + 3 × 1,248,572 + 4 × 1,248,571 = 1,260,000 + 3,745,716 + 4,994,284）。この層は、実装のビルドでは大きい部分が 8,192（32,768 × 0.126 = 4,128.8）、ほかの部分が 4,096（32,768 × 0.1248572 = 4,091.3、32,768 × 0.1248571 = 4,091.3）で、直す前の `main` ではどれも 4,096 である。§5.5.2 の「割合が 2 のべきの逆数をわずかに超える部分」の 0.1〜0.4 ms（掃引 1、JIT）を、製品のビルドの値にする（PR #714 のレビューの提案）。予測時間と測った GPU p50 を並べ、§5.5.2 の「分かっている限界」の値を製品の値に替える。結果（Issue #730、`docs/benchmarks/r3b2-overlap-budget.md` の「行 R3b3」、NativeAOT、3 巡、ほかのプロセスが 2.5〜14.2 コアを使う機械で、GPU はどの回も P0）: `d6-s10-p6-uneven` の GPU p50 は、実装が 17.24〜17.56 ms、直す前の `main` が 21.25〜21.78 ms で、同じ巡で 4.01〜4.41 ms 短い。予測 18.39 ms は実装の値より 0.84〜1.15 ms 長い（高く見積もる側）。対照の `d6-s10-p6` と `d6-s10` の同じ巡の差は −0.47〜+0.01 ms と −0.30〜+0.62 ms で、向きがそろわない。12.6 % の部分を持つ 8 部分の層は、実装（8,192 と 4,096 × 7）が 9.77〜9.84 ms、`main`（4,096 × 8）が 9.73〜9.95 ms で、同じ巡の差は −0.11〜+0.06 ms と、巡の間の幅に入った
  - U-share が S32 より短い 1.09 ms のうち、散る広さの式の見積もり（約 0.4 ms）との差の約 0.7 ms を分ける計測（Issue #625 の 3 回目の決定 2）: U-share・S32・U-big・U-small を同じセッションで交互に測る（§5.5.2 の「ブロック」の「残りを分ける計測」）。結果（同じ記録、3 巡、A, B, C, D, D, C, B, A）: U-share − S32 は同じ巡の平均で −0.96〜−1.06 ms、U-big ÷ S32 は 0.872〜0.891 で、点の数の比 0.9 より 0.009〜0.028 小さい。S32 の 0.9 倍と 0.1 倍で分けると、大きい部分の分が 0.17〜0.51 ms、小さい部分の分が 0.51〜0.89 ms 短く、どの巡でも小さい部分の分のほうが大きい。U-small は描く点が少なく、GPU のクロックが P5（標本の中央 540〜675 MHz）に下がったので、ほかの回と比べられず、部分の時間が和になるかは確かめていない
  - 同じ前提に乗る 2 つの場面（Issue #625 の 3 回目の決定 4。準備の Q5 の 5 と 6）を、1 場面ずつ、上と同じ条件で測り、予測時間と並べる: 1 つのパネルに重ねた 2 つの `Auto` の層（部分は同じ層の中だけで数えるので、どちらの層も 1 部分のブロック 32,768 で描く）と、画面の離れた所に置いた部分（部分の行の割合はブロックの散る広さを、部分が重なるときより小さく見積もる）。結果（同じ記録、3 巡）: 5e6 点の塊（σ 10）の層を 2 つ重ねた場面（どちらも 32,768）は GPU p50 15.00〜15.20 ms で、パネルの予測時間の和 16.55 ms より短い（同じ 1e7 点の 1 部分 18.35〜18.56 ms、2 部分 16.93〜17.20 ms）。画面の 6 か所に離れた塊（σ 5）を塊ごとの 6 部分（割合 1/6 で 8,192）で描く場面は 20.97〜21.21 ms で、予測 17.53 ms より 3.44〜3.68 ms 長い（低く見積もる側）。同じ点の 1 部分（32,768）は 15.90〜15.99 ms で、予測 16.87 ms より短い。離れた部分の向きは、この項目が挙げたとおりだった。予測が 14.1 ms を超えるので、この層を `Auto` は密度で描く
  - 6 色の層（`d6-s10-p6`）を行 R3d3 の 1 つの索引（パネルの中は 1 部分、ブロック 32,768）で描いたときの時間は、行 R3d3 が測る（同じ決定 4。`docs/roadmap.md` の R3d3 の行）
  - 確保: 部分ごとのブロックの点の数は、行の数の整数の比べで求め、確保しない（不変条件 3）。Zero-Alloc の試験（§10）に、不ぞろいな部分の層の生の点のフレームを足す。結果（Issue #730）: `PointBlockTests.ZoomAndPan_AllocateNothing` に、2,160,000 行と 48,000 行 × 5 の層の拡大とパンを足し、確保は 0 B だった。上の 3 項目の計測も、どの回も暖機の後の 600 フレームが 0 B だった
- **クランプする軸の端の山（行 R3b3、Issue #712）**: 記録は `docs/benchmarks/r3b3-clamp.md`。直す前の予測と GPU 時間の差は、§5.5.2 の「クランプする軸」の「計測」にある（両方の軸をクランプした 1.6e7 点と 8e6 点で、GPU 時間は予測の 1.07〜20.0 倍、最も深い表示で 25.5〜50.9 倍）
  - **spike**（2026-12-19 19:42〜20:18、ほかのプロセスが 6.18〜14.82 コアを使う機械で）: 参照機（RTX 3060 Ti、ドライバ 610.88）、`HyperPlot.E2E` の NativeAOT Release。製品のコードは `main` の `7aa73b5` のままで、場面はタグ `r3b3-clamp-pile-spike`（コミット `1654df2`）の `pile`（`PileScene`、`run-r3b3-pile.ps1`）である。両方の軸をクランプした一様な点（4e6・8e6・1.6e7 点）の `Auto` の層 1 つを、1,920 × 1,080 で、直径 1・2・4・6・8・12 DIP と 5 つのビュー（角の山: 幅 1e-3 の箱、左右の辺の山: 幅 1 % の縦の帯、上下の辺の山: 横の帯、両方の山: 幅 0.1 と 0.3 の箱）で描く。3 巡で、点の数の順と直径の順を巡ごとに逆にした。値は、暖機 120 tick の後の 300 tick のうち、生の点で描いた暫定でないフレームで、最も近い `nvidia-smi` の標本が P0 かつ 1,800 MHz 以上のフレームの GPU 時間である。4e6 点の上下の辺の山の 1・2・4・6 DIP は、そのフレームがなかったので除いた。山の点の数は、データのファイルから正確に数えた
  - **当てはめと確かめ**: 純粋な山の形（角、左右の辺、上下の辺）の 1・2・6・12 DIP の 33 場面 93 回で係数を当てはめ、4・8 DIP と 2 つの箱の 53 場面 158 回で確かめた。判定は、境目 14.1 ms と点の数の上限 1e7 で生の点か密度かを決め、GPU p95 が 16.7 ms 以下なら入るとした。回ごとのばらつき（場面の GPU p50 の幅 ÷ 中央値）は、中央 3.7 %、最大 14.2 % だった

    | 形 | 係数 | RMS（当てはめ / 確かめ） | 生の点で 16.7 ms を超える場面（同） | 16.7 ms に入るのに密度にする場面（同） |
    | --- | --- | --- | --- | --- |
    | 直す前（画面の中の点だけ） | – | – | 18 / 37 | – |
    | 角は点ごと、辺は × $A$（採る形） | 41.17、0.2107 | 3.91 / 3.19 ms | 0 / 0 | 4 / 6 |
    | $c_e\,n_e\,A$（Issue #712 の 2026-12-19 の最初の決定） | 0.2977 | 22.39 / 21.60 ms | 6 / 13 | 6 / 3 |
    | 角の係数の 1 項 $c\,n_e$（上から押さえる） | 41.14 | 30.36 / 19.42 ms | 0 / 0 | 15 / 16 |
    | 角は点ごと、辺は × $A$ × 辺の濃さ$^{0.448}$ | 41.18、0.00476 | 2.42 / 2.66 ms | 0 / 1 | 4 / 4 |
    | 安全な側（$\rho$ を端の山との大きいほうにする） | – | 680.85 / 718.89 ms | 1 / 1 | 9 / 13 |

    - 収まるのに密度にする場面のうち、1.6e7 点の 4〜5 場面は、どの形でも点の数の上限（1e7）で密度になる
    - 採らなかった形は `docs/design-decisions.md` にある
  - **実装の計測**（Issue #712 の 2026-12-19 の決定）: 実装のビルドと直す前の `main` を交互に、同じ条件で測る。spike の場面の一部と、直す前の `estimate` の clamp の場面で、予測と GPU 時間を比べる。spike で測っていない次の場面も測る
    - 1 つの軸だけのクランプ（x だけ、y だけ。辺の山だけで、角の山はない）
    - 1 つの角に寄る塊のデータ（角の山が 4 つに分かれず、1 つの画素に積まれる）
    - 4e6 点より少ない点（1e6 点と 2e6 点。辺の山が薄い）
    - 円以外の印（`Square`・`Cross`・`Triangle`・`Diamond`・`X`。式は形によらず円の面積を使う）
    - 合否: 境目の下（生の点）で GPU p95 が 16.7 ms を超える場面、または GPU 時間と予測の差が spike の確かめの組の RMS（3.19 ms）を大きく超える場面が出たら、式も係数も変えずに、値を添えてオーナーに問う
    - 数える費用: 帯を足した `Count` の時間を、記録の前の走査の時間（§9 の「重なりと予算」）と並べて記録する
    - 結果（2026-12-19 と 2026-12-20、`docs/benchmarks/r3b3-clamp.md` の「実装の計測」と「取り込んだ後の測り直し」）: 生の点で 16.7 ms を超えた場面は 0 だった（96 場面）。円の印の予測と GPU p50 の差の RMS は 2.47 ms（29 場面）で、確かめの組の 3.19 ms より小さかった。円以外の印（30 場面、RMS 7.41 ms）と 1 つの角の山（8e6 点・12 DIP で予測 39.99 ms、GPU p50 46.62 ms）が外れ、オーナーはこの形のまま入れて §5.5.2 の「限界」に書き、形ごとの費用を行 R3b6 で測ると決めた（Issue #712）。数える費用は、両方が生の点で描いた 58 場面で 1 フレームの CPU 時間の p50 の差（fix − main）が中央 +0.030 ms（−0.228〜+0.177 ms）で、回の揺れと分けられなかった
- **散布の色のカテゴリと点ごとの色（行 R3d1〜R3d3、Issue #499）**: 行 R3a と同じ条件（NativeAOT、フレームの間隔 16.7 ms、参照機、GPU のクロックを記録）で測る。値を決める計測は試作（Issue #517）で行い、結果はその Issue の `## Result` に書く。行の実装は同じ場面で測り直し、`docs/benchmarks/r3d1-category-density.md`・`r3d2-encoding.md`・`r3d3-one-index.md` に記録する。比べるのは要件の値と、行 R3b1（`docs/benchmarks/r3b1-density.md`）と行 R3a（`docs/benchmarks/r3a-points.md`）の同じ場面である
  - 要件 P-3（行 R3d1・R3d3）: カテゴリの密度の全体表示から拡大とパンの台本（行 R3b1 と同じ形）。1e8 点と 1e9 点（`float` の x と y、メモリマップ）を 8 カテゴリ、1e8 点を 64 カテゴリ、K = 256 も。1,920 × 1,080 と 3,840 × 2,160。1 フレームの CPU 時間と GPU 時間の和の p95 を 16 ms と比べる。合成の段（中間テクスチャへの加算と解く段）の GPU 時間を分けて書く
    - 結果（2026-12-22、`docs/benchmarks/r3d1-category-density.md`）: メモリの上の 1e7 点と 1e8 点で、どの部分もパネルの全体に重なるデータ。1,920 × 1,080 の CPU 時間と GPU 時間の和の p95 は、K = 8 で 6.6〜8.6 ms、K = 64 で、製品は 14.2〜16.0 ms、試作は 14.2〜20.6 ms だった。K = 256 は GPU 時間の p50 だけで 51〜53 ms で、P-3 に入らない。時間は、重なる部分の数 × 画素の数でほぼ決まる。1e9 点の 8 カテゴリと、3,840 × 2,160 の K = 256 は測っていない
  - 要件 P-4（行 R3d2・R3d3）: 1e7 点の数の列の色の層と、`SizeBy`（直径 2〜12 DIP）の層、8 カテゴリと 64 カテゴリを 1 つの索引で描く層の全体表示と拡大の台本。CPU 時間と GPU 時間の和の p95 を 16.7 ms と比べ、全部が常駐するまでのフレームの数（§5.5.2 の計算では 39）を書く
    - 結果（行 R3d2、Issue #865、`docs/benchmarks/r3d2-encoding.md` の「描画」。ほかのプロセスが 15.2〜15.9 コアを使う機械で）: 1e7 点の `Auto` の層の全体表示とパンは、色が 14.34〜15.87 ms（生の点）、大きさと、色と大きさが 1.14〜2.61 ms（密度）で入る。拡大して戻る台本は、色が 13.17〜15.38 ms で入り、大きさのある層は 18.92〜19.59 ms で超えた。超えたフレームは、GPU のクロックが低い段にいる間のものと、生の点と密度が替わる前後にページを送るフレームである。1e8 点の同じ台本は、列のない層も含めて 15.90〜23.78 ms だった。全部が常駐するまで 42〜44 フレーム
  - 要件 P-8（行 R3d1・R3d2）: カテゴリごとの密度のタイルと、数の色の層の和のタイルの、元データに対する割合（10 % に入れる）。エンコードの写しの大きさ（例外、§3.4）。平均の色のタイルとエンコードの写しの、1e8 点の時間とメモリは `docs/benchmarks/r3d2-encoding.md`
  - 構築（行 R3d2・R3d3）: 1e9 点のエンコードの列の並べ直しの時間と、1 つの層を 256 パネルに分けた 1e9 点の索引の構築の時間（要件 P-15 と比べる）。色のカテゴリで分けた層（8 カテゴリと 64 カテゴリ、1e8 点と 1e9 点、一様と塊）の、仕様を渡してから粗い密度が描かれるまでの時間（行 R3d3。要件 P-15 の「いちばん粗い密度は 10 秒以内」と比べ、行 R3b1 の部分ごとの索引の 7.6〜8.0 秒（1e8 点の塊、PR #529）を並べる。Issue #499 の決定 23）
- **散布のヒットテストと選択（行 R3c、Issue #471）**: 行 R3a と同じ条件（NativeAOT、1,920 × 1,080、フレームの間隔 16.7 ms、参照機、GPU のクロックを記録）で測り、`docs/benchmarks/r3c-hittest.md` に記録する。比べるのは要件の値である（main は索引の道の層に答えない）
  - 要件 P-5: 1e9 点（`float` の x と y、メモリマップ）の一様な分布と、外れ値のある塊の分布で、シードつきの 1,000 か所の `HitTest` の 1 回の CPU 時間の p50 と p99 を、p99 1 ms と比べる。`XY` と `X` の両方のモードで、半径はホバーの既定の 8 DIP。生の点で描いている画面（拡大して画面内の点がしきい値以下）と、密度で描いている画面（全体表示）の両方。塊の分布は、カーソルが塊の中心にかかる場所を含める。`Auto` の層では、定義域の辺の 1e-6 の幅の表示も測る（`X` のモードが最も多くの葉を読む入力。Issue #526 の 2026-11-21 の Decision で足した）。探し方は、試作（Issue #496、ブランチ `spike/r3c-nearest`）の計測で決めた最良優先の探しである（§6.3 の「散布の索引の道」、Issue #471 の決定 19・20）。試作は塊の分布を 1 場面（`XY`、印の半径 0、1 % の表示）しか測っていないので、残りの塊の場面（`SizeBy` の層の印の半径 8 画素、`X` のモード、0.01 % の表示、カーソルが塊の中心と縁にかかる場所）をここで測る。答えの正しさも、全部の葉を読む参照と比べて確かめる。正しさは、答えの距離が参照の最も近い距離から 0.5 画素以内であること（決定 21）。参照は塊の中心で 1 か所に 1〜3 秒かかるので、参照と比べる地点は絞る
  - 要件 P-6: 1e7 点の層で、1e7 点すべてを選んで強調したまま、マウスだけを 300 フレーム動かす（行 I2b のホバーの場面と同じ方法）。1 フレームの CPU 時間と GPU 時間の p95 を 2 ms と比べる。選択を変えたフレーム（残す層を描き直す）の時間も並べる。投げ縄でパネルを覆う葉の塗りの場面（2e5 点の密度。Issue #526 の 2026-11-14 の Decision）と、選択（投げ縄と矩形）を置いたままビューを替えるフレーム（Issue #526 の 2026-11-21 の Decision で足した）も測る
  - 確保: ヒットテストと、強調したマウスだけのフレームが、温まった後に 0 B（Zero-Alloc の試験、§10）
  - 結果（Issue #526、`docs/benchmarks/r3c-hittest.md`。ほかのプロセスが 1.7〜15.6 コアを使う参照機）: 要件 P-5 は、密度で描いている画面が p99 7.5 µs 以下、生の点の `XY` が p99 347 µs 以下（一様 189〜347 µs、塊を `Points` で描いた場面 23〜189 µs。印の半径 1 画素と 8 画素、行の点・塊の中心・縁）で収まる。`X` のモードは、一様の 1 % の表示では p99 181〜241 µs だが、拡大した表示で超える（一様の 0.01 % の表示で p99 5.1〜5.7 ms、1e-6 の表示で 27.2〜28.2 ms、塊の `Points` の 0.01 % の表示で 1.29〜2.72 ms）。`X` のモードは箱までの距離が x の差だけなので、x の差が 0.5 画素以内の点が見つかるまで、カーソルの列の葉を画面の外まで読んだ（一様の 1e-6 の表示で最大 1,885,338 点）。試作（Issue #496）は探しに表示の矩形を渡していて、製品にはその制限がなかった。Issue #569 で、`X` をパネルの中に描かれた点だけを答える形に直す（§6.3 の「散布の点が答える範囲」と、下の「要件 P-5 の `HitMode.X` の測り直し」。CPU の道とそろえる設計の変更を先に出す。オーナーの決定、2026-11-21、Issue #526 の Decision）。#569 を行 R3c の残りとし、#569 を閉じる PR が行を `done` にして **今** を動かす。それまで行は `in-progress` のままにする。索引の道には `SizeBy` がまだないので（行 R3d2）、印の半径 8 画素は層の `Size` 16 DIP で作った。答えは、全部の葉を読む参照と比べた 20,988 か所で食い違いが 0 件で、最も近い距離から 0.498 画素以内だった。要件 P-6 は、1e7 点をすべて選んだマウスだけのフレームが、CPU 時間の p95 で 0.43 ms 以下、GPU 時間の p95 で 0.94 ms 以下（P8 の 210 MHz）で収まる。選択を変えたフレーム（1e7 点）は、矩形で CPU 時間と GPU 時間の和の p95 が 8.1〜8.2 ms、投げ縄で 11.2〜11.7 ms。投げ縄でパネルを覆う葉の塗り（Issue #526 の 2026-11-14 の決定で足した場面。2e5 点の密度）は、選択を置いたフレームと、投げ縄を置いたままビューを替えるフレームの CPU 時間が p50 12.3〜13.2 ms（ほかのプロセスが 9.6 コア以上の周は 21.1〜24.4 ms）で、矩形の 25〜50 倍だった。マスクの語を読んで行ごとの連続を出す形に直した（Issue #576。#570 と同じ PR。オーナーの決定、2026-11-21、Issue #526 の Decision）。直す前と後を交互に測ると、この 2 つのフレームの CPU 時間の p50 は 12.6〜19.6 ms から 2.8〜4.3 ms になり（ほかのプロセスが 0.9〜10.4 コアを使う参照機）、タイルの密度と生の点の同じフレーム（2.9〜3.1 ms）と同じ重さになった。和の p95 は 16.7〜27.7 ms から 5.6〜9.0 ms。確保は、ヒットテストと強調したマウスだけのフレームが 0 B。投げ縄の選択を置いたフレームと、投げ縄を置いたままビューを替えるフレームは、NativeAOT で 1 フレームに 99,360 B を確保していた（画素の行ごとの `Span<float>.Sort()` が 1 回 48 B。Issue #570）。比べる関数を渡さない並べ替えは NativeAOT だけで確保するので、フレームの経路の並べ替えは静的な比べる関数を渡す（`SpanSort`）。直した後は 0 B である。その後に残った投げ縄のフレームの CPU 時間の 72 % は、マスクのビットを 1 画素ずつ立てるループだった。交点の間の列を、両端の語に 1 回ずつと間の語の全部で立てる形に直した（Issue #591。オーナーの決定、2026-11-21）。直す前と後を交互に測ると、投げ縄を替えるフレームと投げ縄を置いたままビューを替えるフレームの CPU 時間の p50 は、葉の塗り・タイルの密度・生の点のどれでも 3.2〜5.3 ms から 1.2〜2.3 ms になった（ほかのプロセスが 1.9〜16.0 コアを使う参照機。ほかのプロセスが 4.2・4.5 コアの組では 3.15 ms から 1.17 ms）
  - 要件 P-5 の `HitMode.X` の測り直し（Issue #569 の 2026-11-21 の決定。Issue #569 を閉じる PR）: 行 R3c の最初の計測（PR #574 の記録）で、索引の道の `X` のモードは、拡大した表示で 1 ms を超えた（一様な 1e9 点の 0.01 % の表示で p99 5.1〜5.7 ms、1e-6 の表示で 27.2〜28.2 ms。塊の `Points` の層の 1 % の表示で 0.66〜1.35 ms、0.01 % の表示で 1.29〜2.72 ms。塊の `Auto` が生の点に切り替わった 1e-6 の表示で 2.1〜2.6 ms）。パネルの中に描いた点だけに答える形（§6.3 の「散布の点が答える範囲」）にした後、同じ場面（一様と塊、1 %・0.01 %・1e-6 の表示、`X` と `XY`、印の半径 1 画素と 8 画素、`Auto` と `Points`）を、同じ条件（NativeAOT、参照機、1,920 × 1,080、半径 8 画素、1,000 か所、ほかのプロセスのコアを記録）で測り直す。場面ごとに、時間の p50・p99・最大と、読んだ点とセルの p50・p99・最大を、直す前の値と並べる。答えは、全部の葉を読む参照のうち、パネルの中に描いた点だけと比べる（0.5 画素以内）。`XY` と密度の値が、直す前から変わらないことも確かめる。CPU の道（131,072 点）の `X` と `XY` も測り、行 R3a の記録（p99 0.25 ms 以下）と比べる。縦線の場面（§6.3 の「散布の点が答える範囲」の限界）も、同じ条件で測る。データは 1e9 点で、x が 1e6 通りの値に 1,000 点ずつ並ぶものと、1,000 通りの値に 1e6 点ずつ並ぶものの 2 つ（どちらも y は [0, 1) の一様、シード 1）である。`Points` の層で、x は線が 1 本だけ見える幅まで拡大し、y は全体と 1 % の表示、`X` のモードで、カーソルは線の上と、線から 1・4・8 画素の x に、y を変えて 1,000 か所ずつ置く。時間と、読んだ点とセルの p50・p99・最大を記録する。この場面は限界として書いたもので、行を `done` にする判定には入れない。P-5 に収まらない値が大きければ、その値を Issue #569 に書き、上限の要否をオーナーが決める（Issue #569 の、PR #581 のレビューについての 2026-11-21 の決定）。縦線の場面のほかの p99 が 1 ms に収まれば、同じ PR で、要件 P-5 の行に結果を書き、ロードマップの行 R3c を `done` にして「今」を次の行へ動かす。縦線の場面のほかに収まらない場面が残れば、その場面と値を記録して、行は `in-progress` のままにする
  - 測り直しの結果（Issue #569 を閉じる PR、`docs/benchmarks/r3c-hittest.md` の「Issue #569 の測り直し」。NativeAOT、コミット `35381f7`、ほかのプロセスが 0.7〜10.4 コアの参照機）: 生の点の `X` は、一様で p99 204〜325 µs（直す前の 0.01 % の表示 5.1〜5.7 ms、1e-6 の表示 27.2〜28.2 ms）、塊の `Auto` が生の点に切り替わった 1e-6 の表示で 169〜215 µs（前 2.1〜2.6 ms）、塊の `Points` で 114〜340 µs（前 0.66〜2.72 ms）で、縦線の場面のほかはどれも要件 P-5 に収まる。読んだ点は、一様の 1e-6 の表示で p99 1,178,324 点から 3,952 点、塊の `Points` の 0.01 % の表示で 64,882 点から 5,100 点になった。`XY` は、どの場面も読んだ点が直す前と同じ数で、時間の p99 は 35〜319 µs。密度は p99 5.9 µs 以下。答えは、パネルの中に描いた点だけの参照と比べた 42,532 か所で食い違いが 0 件、最も近い距離から 0.492 画素以内だった。縦線の場面は、カーソルが線の上なら p99 119 µs 以下で、線から 1・4・8 画素では、y の全体の表示で 1,023 セル・195 万〜200 万点を読み p99 36.6〜56.2 ms（1e6 本で 36.6〜37.4 ms、1e3 本で 49.4〜56.2 ms）、y の 1 % の表示で 25 セル・2.3 万点を読み p99 447〜619 µs だった。y の全体の表示の値は P-5 の 37〜56 倍で、オーナーは、読む点に上限を置かず、限界として記録すると決めた（2026-11-22、Issue #569 の Decision）。CPU の道（131,072 点）は、main と交互に 3 回ずつ測って `X` と `XY` の p99 が 0.45〜0.93 ms で、main（0.48〜1.05 ms）と回の揺れの中で同じだった。行 R3a の記録（p99 0.26 ms 以下）より遅いのは main も同じで、この PR の変更によらない。main の 1 回は `XY` の p99 が 1.054 ms で 1 ms を超えた。遅くなった変更は、行 R3c の 1 本目（PR #537）の `d9ccc2e` だった。0.5 画素の中で行の小さい点を答えるための 2 回の走査で、どの点もインライン化されない判定の関数を通った（Issue #607、`docs/benchmarks/r3c-hittest.md` の「Issue #607: CPU の道の遅れ」）。1 回目の走査で x の差が届く範囲の外の点をその場で飛ばし、2 回目の走査を最も近い点より前の行に限った後は、答えを変えずに、ほかのプロセスが 6.1〜15.6 コアの参照機で、16 回の `X` の p99 が 0.447 ms 以下、`XY` の p99 が 0.628 ms 以下になった（同じ回の main は 16 回のうち 13 回で `XY` の p99 が 1 ms を超えた）
  - 間引いている `Points` の層のヒットテスト（描く点だけに答える。§6.3）は、行 R3b2 の実装の 6 本目の PR で測る（順番を逆数で求める判定を入れた `X` と `XY` の時間）。結果（Issue #674、同じ記録）: 4.4e7 点の全体表示、1,000 か所、半径 8 DIP で、段 1/2 の層は `X` の p50 44.0〜48.3 µs・p99 55.6〜136.9 µs、`XY` の p50 41.7〜43.1 µs・p99 49.5〜86.6 µs、全部の点を描く同じ層（予算 1 GiB）は `X` の p50 56.4〜62.0 µs・p99 65.9〜109.0 µs、`XY` の p50 52.4〜55.0 µs・p99 62.3〜121.4 µs。描く点だけを候補にするので短く、要件 P-5 の 1 ms に入る
- **選択のない常駐の印（行 R3c2、Issue #617）**: 行 R3a と同じ条件（NativeAOT、1,920 × 1,080、フレームの間隔 16.7 ms、参照機、GPU のクロックとほかのプロセスのコアを記録）で、1e7 点・6 DIP・不透明度 0.6 の全体表示を、1 部分（ブロック 32,768）、8 部分、64 部分、6 つの形の一様と中央の塊、1 部分の矩形と投げ縄の選択のある場面で、直す前のビルドと交互に測る（Issue #617 の決定 3）。比べるのは同じ組の前の側と、Issue #592 の読みを外した版である。結果は §6.4 の「強調のない run の描き方」と `docs/benchmarks/r3c2-no-depth-read.md` にある
- **索引の道の polar の点（行 R3e2、要件 P-4・G-7、Issue #504・#806）**: 角度の写し方の値は試作（Issue #514）で決めた（§5.5.2 の「索引の道の polar（行 R3e2）」の「角度の写し方」）。行 R3e2 の実装は、行 R3a と同じ条件（NativeAOT、1,920 × 1,080、フレームの間隔 16.7 ms、参照機、GPU のクロックとほかのプロセスのコアを記録）で、製品の道を測り、`docs/benchmarks/r3e2-polar-points.md` に記録する（Issue #806 の決定 2・3）
  - 要件 P-4: 1e7 点の polar の層（theta = x、`InnerRadius` 0、不透明度 0.6）の全体表示を、直径 2 DIP と 6 DIP、一様と中央の塊の 4 場面で、`Draw` を `Auto` にして測る。1 フレームの CPU 時間と GPU 時間の和の p95 を 16.7 ms と比べる。直径 6 DIP・中央の塊（試作で GPU の p95 だけで 19.5〜20.5 ms）が、時間の段で間引いて入るかを確かめ、描いた段を記録する。同じ 4 場面を `Points` でも測り、間引かない場合の時間を並べる
  - 予測時間の当てはまり: 各場面と、時間の段の各段で描いたときの、予測時間（§5.5.2 の「予算と時間の段」の $\hat{T}_s$）と測った GPU 時間を並べる。試作では、polar の層は cartesian の常駐の点より、直径 6・中央の塊で 18〜22 % 長かった。予測時間が測った時間を下回り、境目の下の段で 16.7 ms を超える場面があれば、係数か ρ の求め方を polar 用に直すかをオーナーに問う
  - 段の動き: 中央の塊の層を拡大して戻す台本で、時間の段が帯の中で行き来しないこと（段が替わったフレームの数）と、送り直しのバイトを記録する
  - 確保: どの場面も定常で 0 B（角度の表を作るのは配置が変わったフレームだけ）
- **3D の点と八分木（行 K2、要件 P-11・P-16・P-8、Issue #477）**: 値は試作（Issue #477、ブランチ `spike/477-points3d`）で決め、結果と再現の手順はその Issue の `## Result` にある。試作の条件は、NativeAOT の Release（win-x64）、1,920 × 1,080 のオフスクリーン、参照機の GPU（決定性は WARP も）、点は箱 [-1, 1]³ の一様な分布と中心の塊（各軸 σ = 0.2）でシード 1、仰角 30°・視野角 45° で鉛直軸のまわりを 600 フレームで 1 周するオービット（前の 120 フレームは捨てる）、フレームは 16.7 ms の周期、GPU の時間はタイムスタンプのクエリ、GPU のクロックは `nvidia-smi` で 200 ms ごと、3 巡（偶数の巡は逆の順）である。ほかのプロセスの CPU は `watch-machine.ps1` で記録し、ほかのプロセスの GPU の使用は記録していない。WARP の時間は測らない（Issue #477 の決定 11）。行 K2 は、同じ場面を製品の道で測り直し、実行ごとにほかのプロセスが使ったコアを記録して（`.cursor/rules/bench.mdc`）、`docs/benchmarks/k2-points3d.md` に記録する。比べるのは要件の値と試作の値である
  - 要件 P-11: 1e9 点（一様と塊）を予算 1e7・格子 64³ で回し、1 フレームの CPU の時間と GPU の時間の和の p95 を 16 ms と比べる（Issue #477 の決定 8・23。P-4・P-12・P-13 と同じ判定）。直径 2 DIP と 6 DIP の円で測り、3D の印の形と DIP の大きさの扱いを決める。視点が止まった後の描き足し（§13.3）のフレームの時間と、全部を描き終えるまでのフレームの数も測る（Issue #477 の決定 12）
  - 要件 P-16: 1e9 点で、1 回 1,000 問（オービットの 20 フレーム × カーソル 50。半分は箱の投影の中のランダムな位置、半分はデータの点の投影）、半径 4 px、スレッドを論理プロセッサ 2 に固定して、レイのヒットテストの p99 を 3 ms と比べる。1e8 点では 1 ms と比べる（Issue #477 の決定 9・26・28。試作の値は最も手前の点の基準で、製品の値は画面の距離の基準で測った）。答えは、数を絞った問いで全点の総当たりと比べる
  - 構築: 1e9 点の八分木の構築の時間（ワーカー 8 本と既定の数）、使ったコアの数と時間、ピークのメモリ。値は要件に書く（Issue #477 の決定 10）。試作の 1e8 点は 3.6〜5.5 秒（ワーカー 8 本）
  - メモリ: 写しと節点の表の、元データに対する割合（要件 P-8）。GPU に置くページの数とバイト数。1e8 点と 1e9 点で、どのページとビューも作れること
  - 確保: 回転と描き足しとヒットテストが、温まった後に 0 B
- **大きさと形のチャネル（行 R3f、Issue #448）**: 行 R3a と同じ条件（NativeAOT、1,920 × 1,080、フレームの間隔 16.7 ms、参照機）で測り、`docs/benchmarks/r3f-size-shape.md` に記録する
  - CPU の道: 131,072 点の層の 1 フレームの CPU 時間と GPU 時間と確保を、チャネルなし、`SizeBy` だけ、`ShapeBy` だけ（6 カテゴリ）、両方、で比べる。チャネルなしは行 R3a の値（`docs/benchmarks/r3a-points.md`）と比べる
  - 索引の道: 1e7 点を 6 つの形に分けた層（直径 6 DIP、不透明度 0.6）の全体表示のフレームの時間を、同じ点を 6 つの色に分けた層と比べる（部分の数が同じで、形だけが違う）。形ごとの GPU 時間（1e7 点を 1 つの形で描いた 6 回）も並べる。6 つの形に分けた層は、CPU 時間と GPU 時間の p95 の和を要件 P-4 の 16.7 ms と比べる。行 R3a では、8 カテゴリに分けた同じ大きさの層が 17.5〜17.6 ms で超えた（`docs/benchmarks/r3a-points.md`）。超えたら、行 R3a の超えた場面と同じく行 R3b（分けた後は R3b2）に送り、値を記録とロードマップの行に足す（行 R3f では縮めない）
  - 注釈: マーカーの注釈 1,024 個のフレームの CPU 時間を、`DrawMarkers` に移す前と後で比べる。結果（Issue #454、`docs/benchmarks/r3f-size-shape.md`）: CPU 時間は p50 で 1.67〜2.00 ms から 0.65〜0.68 ms、p95 で 2.51〜3.38 ms から 1.06〜1.13 ms。GPU 時間の p50 は変わらず（1.2〜1.4 ms）、p95 は下がった（9.3〜9.6 ms から 2.7〜3.1 ms）。p95 が下がった理由は、フレームを分けて読んでいないので確かめていない。6 つの形の GPU 時間は 3 つの形と同じ（p50 1.33〜1.38 ms）。確保は、2 周目に 104 B が 1 回出る実行が前にも後にもあり、Issue #141 に書いた
  - 確保: どの場面も定常で 0 B（不変条件 3）
  - 結果（Issue #456、`docs/benchmarks/r3f-size-shape.md`）: CPU の道は、同じ巡のチャネルなしに比べて CPU 時間の p50 が `SizeBy` で 1.7 倍、`ShapeBy` で 1.4〜2.0 倍、両方で 1.9〜2.1 倍（点の大きさをまとめて読む形にした後）で、CPU 時間と GPU 時間の p95 の和はどれも 13.3 ms 以下。索引の道の 6 つの形に分けた 1e7 点の層は、GPU 時間の p50 が 17.3〜18.0 ms で 16.7 ms を超え、行 R3b（分けた後は R3b2）に送った。6 つの色に分けた層（15.5〜16.1 ms）より遅いのは、部分がどれも同じ色であることからで、形の違いからではない（同じ列で色と形に分けた層は 15.4 ms）。その GPU の中の理由は確かめていない。どの場面も定常の確保は 0 B
- **グループで分けた線（行 R3g、Issue #846）**: 1,920 × 1,080、NativeAOT の Release、太さ 1、不透明の 1 つの色で、x の範囲の半分を見るビューを毎フレーム動かし、100・1,000・5,000 系列（1 系列 1,000 行）の 1 フレームの CPU 時間と GPU 時間と確保を測る。行が区間に並ぶ形と混ざる形の両方で測り、CPU 時間は、計画（M4 と記録）と、GPU の呼び出しに分ける。合否は置かない（目標を超える本数は、行 R3g の後半の密度が受け持つ）。記録は `docs/benchmarks/r3g-group.md`。結果は、5,000 系列（描く線分 250 万本）で p50 が CPU 48 ms・GPU 37 ms、1,000 系列（50 万本）で 9.6 ms・7.2 ms だった
- **線分ごとの色（行 R3e4、Issue #799 の決定 3、Issue #810 の決定 1・3・6・8）**: 参照機（RTX 3060 Ti）、1,920 × 1,080、NativeAOT の Release、太さ 1、不透明で、16.7 ms ごとに 1,200 フレームを交互に 3 巡測る（試作 #516 と同じ）。GPU のクロックの段（P0〜P8）を回ごとに記録し、低いクロックの段の回も含めて、1 フレームの GPU 時間の p50 と p95 を要件 P-3（p95 で 16 ms 以下）と比べる。記録は `docs/benchmarks/r3e4-segment-colors.md`
  - 場面: 全高の rule 131,072 本、端の線のある errorbar 131,072 本、シードつきの一様な位置の長さ 64 画素の segment 131,072 本と、polar のパネルの rule（同心円と放射線）と errorbar の 131,072 本。cartesian の rule と errorbar は試作 #516 の値（rule 10.23〜10.40 ms、errorbar 5.12〜5.22 ms）と、同じ要素を定数の色で描く今の製品の描き方と並べる
  - 記録の段: 131,072 要素の記録の段の CPU 時間の p50 と p95 と、1 フレームの確保（0 B）。24 B の記録を 32 B にそろえた形と比べ、ストアの止まりが見えたら 32 B にする（Issue #810 の決定 6）
  - polar の全高の rule 131,072 本の円は、1 フレームの送りが 3,145,728 B（3.0 MiB）のまま、扇の四角が 13,631,488 個（1 本 104 個）になる。GPU 時間はこの場面で確かめる（Issue #810 の決定 8）
  - 全高の円が 1 本だけの層: polar の全高の円 1 本と短い弧 131,071 本を 1 つの層に置いた場面も測る。インスタンスは要素 × 部品 × S で、S は層の部品の n の最大（半径 540、ε = 0.25 の全高の円で 104）なので、短い弧の要素も 104 個の四角を作り、n より後の四角を面積 0 にして捨てる（頂点シェーダの仕事は残る）。この場面で、その無駄を測る。無駄で P-3 を超えたときに、要素で描く上限を下げるより先に試す形として、層を n の大きさで 2 つの描画（短い弧と長い弧）に分ける形がある（§5.3 の「四角」）
  - ヒットテスト: 数の色の errorbar の 1 回の `HitTest` の CPU 時間の p99 を、要件 P-5（p99 1 ms 以下）と比べる。1 要素に 3 つの距離（縦線と端の線 2 本）を求め、カテゴリの x では全部の行を読むので、1 要素の仕事は矩形より重い。設計に書いた p99 0.37〜0.56 ms は矩形 131,072 個で測った値（`docs/benchmarks/i2c-hittest.md`）で、errorbar の値はこの計測で確かめる（Issue #810 の決定 1）
  - P-3 を超えたら、要素で描く上限（cartesian と polar）をどうするかを、オーナーに問う
- **3D の線（行 K3、要件 K-3・P-8、Issue #488）**: 値は試作（Issue #488、ブランチ `spike/488-lines3d` の `de7e313`・`185de83`・`98b92dd`）で決め、結果と再現の手順はその Issue の `## Result` にある。試作は CPU だけで、GPU を使わない。条件は、NativeAOT の Release（win-x64）、参照機、1,920 × 1,080、垂直の視野角 45°、許容 1 画素。データは、1e8 頂点（検算は 1e6 頂点）のランダムウォーク（各軸 N(0, 1) の歩幅）とノイズのあるらせん（半径 1・100 回転、各軸 N(0, 1e-4²) のノイズ）をシード 1 でメモリに作り、各軸を [0, 1] に正規化したもの。場面は、仰角 30° で 600 フレームに 1 周するオービットと、中央の頂点を中心に 600 フレームで 1 倍から 1,024 倍まで拡大する zoom-x・zoom-z・zoom-xyz（x だけ、z だけ、3 軸とも）で、暖機は 60 フレーム。フレームの外の取り出しは、60 Hz のフレームのスレッド（`timeBeginPeriod(1)`）と 8 本の取り出しのスレッドで、プロセスの優先度は High。最後の測定は 3 巡（2 巡目はデータごとに順を逆にした）。ほかのプロセスの CPU は、台本が 5.6〜5.7 秒ごとに残したプロセスごとの CPU 時間から数え、回ごとの平均で 0.36〜9.0 コア、最大 14.1 コアだった
  - 行 K3 は、同じ場面を製品の道で測り直し、実行ごとにほかのプロセスが使ったコアを `.cursor/rules/bench.mdc` の方法（`GetSystemTimes` の機械全体の時間から、計測のプロセスの木を引く）で記録して、`docs/benchmarks/k3-lines.md` に記録する。比べるのは要件 P-17 の値と試作の値である
  - 試作が測っていないもので、行 K3 で測るもの: 取り出した線を GPU で描く時間（オービットで約 36 万〜38 万頂点、zoom-x で最大約 450 万頂点。フレームの周期で出し、GPU のクロックを記録する）。この時間から、不変条件 2 の例外の、1 回の取り出しの頂点の数の上限を決める（Issue #488 の決定 11）。ワーカーを通常の優先度にしたときの線の遅れ（試作は優先度 High、Issue #488 の決定 10）。回している間の、2D のパネル（同じ図のほかのプロットを含む）の 1 フレームの CPU 時間と GPU 時間を要件 P-1・P-4 と比べ、索引とピラミッドの構築の遅れも記録する（取り出しが同じプールの 8 本を使うため、§13.4、PR #544 のレビュー）。回している間に、古い視点の線を今の視点で描いたときの画面上の誤差。1e9 頂点の取り出しの時間と線の遅れを測り、大きさによる伸びを記録する（要件 K-3 は 1e8 頂点までなので、記録だけで目標と比べない。Issue #488 の決定 13）。ランダムウォークの 1 節点の時間は、1e6 頂点の 45.7 ns に対して 1e8 頂点で 149.8 ns と 3.3 倍になったので、その中身のキャッシュの外れも数える。拡大の場面で、取り出す頂点がその視点だけの画面の DP の p95 4.9〜15.5 倍になるのは、どの節点で上限が緩いためか
- **3D の面・メッシュ・ボリューム（行 K4・K5・K6、要件 P-12・P-13・P-14）**: 値は試作（面は Issue #489、メッシュと半透明は Issue #490、ボリュームは Issue #491）で決め、結果と再現の手順は各 Issue の `## Result` にある。共通の条件は、NativeAOT の Release（win-x64）、1,920 × 1,080、参照機の GPU（RTX 3060 Ti。割れ目と決定性は WARP も）、軸の箱の z 軸の周りを 600 フレームで 1 周する仰角 30° のオービット（前の 120 フレームは捨てる）、フレームは周期で出し、GPU の時間はタイムスタンプのクエリ、GPU のクロックは `nvidia-smi` で 200 ms ごとに記録した。行の実装は同じ場面で測り直し、実行ごとにほかのプロセスが使ったコアを記録して（`.cursor/rules/bench.mdc`）、`docs/benchmarks/k4-surface.md`・`k5-mesh.md`・`k6-volume.md` に記録する。比べるのは要件の値と試作の値である
  - 面（行 K4、要件 P-12）: 10,240 × 10,240 セルの面（滑らか・ノイズ 0.02・スパイク 1,000 本、等間隔と非等間隔の格子、seed 1）、画面上の誤差の上限 1 画素、プール 256 MiB、3 巡。試作の結果は §13.5。試作の間、別のセッションのテストが走り、ほかのプロセスの CPU は中央値 2.6 コア、9 割点 7.0 コア、最大 12.0 コアだった（遅かった場面はどれも GPU で律速）。行 K4 は、ノイズの面の 64² を 260 × 260 の面で、タイルの予算を変えて測り、予算・三角形の数・GPU の時間・残った誤差（描いたタイルの画面上の誤差の最大）の関係から予算の値を決める（Issue #489 の決定 1）。P-12 は 1 フレームの CPU の時間と GPU の時間の和の p95 で判定する（Issue #489 の決定 6）。どの場面でも、そのフレームの残った誤差を時間と並べて記録する。視点が止まって 1 画素まで描くフレーム（決定 7）の時間も、ノイズの面で測る。割れ目の試験は §13.5 の数え方による
  - メッシュと半透明（行 K5、要件 P-13）: 1e7 三角形の blob と surface（seed 1、軸ごとの拡大 (1, 1, 0.6)）、不透明と不透明度 0.5 の WBOIT、3 巡。試作の結果は §13.5 と §13.7。試作は、ほかのプロセスの CPU を記録していない（前後の計測とは重ならず、40 秒後の別の計測の記録では、別のセッションのテストが 1〜2.6 コアを使っていた）。行 K5 は、メッシュが画面の大部分を覆う向き（近いズーム）の P-13 を測り（Issue #490 の決定 1）、式 10 の重みで、行 K1 の近い面と遠い面（§13.7）を使って参照との ΔE00 を測り直す
  - ボリューム（行 K6、要件 P-14）: 生成した 512³ と 1024³ の場（smooth は seed 1、noisy は seed 2、`R16_UNORM`、ゴースト 1）、半透明とほぼ不透明の伝達関数、早い打ち切りのしきい値 0.95 と 0.99、ブロック 64³ と 32³、フレームは 33.3 ms ごと、3 巡（巡ごとにブロックの順を入れ替えた）。試作の結果は §13.6。試作は、ほかのプロセスの CPU を記録していない。行 K6 は、8 回の `Load` と sampler の補間の速さを同じクロックの状態で測り直し（Issue #491 の決定 5）、noisy 512³ を 256 MB のアトラスで描く場面で、粗い段に下げる規則（決定 3）でヘッドレスの描画が終わることと、そのときの段を記録する
- **3D の小さい道（行 K1、Issue #509）**: 行 R3a と同じ条件（NativeAOT、1,920 × 1,080、フレームの間隔 16.7 ms、参照機、GPU のクロックを記録）で測り、`docs/benchmarks/k1-3d.md` に記録する。線と印の深度の書き方の比べは、試作（Issue #513）の記録で、ADR 0004 にまとめた
  - フレーム: 131,072 行の 3D の point の層と line の層（`double` の x・y・z、一様な分布と酔歩）を、`OrbitTool` の台本で回し続けるフレームの CPU 時間（段ごと）と GPU 時間。画素の位置を求めて持つ走査（Issue #509 の決定 25）の分は、同じ走査で `Vector3` だけを作るフレームと比べて出す。層が 1・2・4 つの場面も並べ、CPU 時間と GPU 時間の p95 の和を、フレームの間隔 16.7 ms と比べる（3D の目標の値は、要件 §5 の P-11 などを各行の試作で確定する、§13）。行 R3a の CPU の道の値（`docs/benchmarks/r3a-points.md`）を並べる
  - 結果（行 K1b、エンジンを通さず `RenderList` に直に記録する場面）: 131,072 行の 1 層の和の p95 は、線の `TestWrite` で 6.7〜8.2 ms、印の `TestWrite` で 7.0〜9.6 ms（1,920 × 1,080 と 3,840 × 2,160）で、フレームの間隔に入る。4 層では、印は 11.4 ms と 14.4 ms、線は 13.7 ms と 14.1 ms で入る。ただし、線の 4 層は、機械の負荷が高いとき（回の前の CPU の負荷が 68 % と 59 %）に 19.7 ms と 20.5 ms で入らない。確保は 0 B。線の 4 層は、行 K1c でエンジンのフレームとして測り、16.7 ms を超えたままなら層の記録をワーカーに分ける（Issue #843 の決定 1）。`docs/benchmarks/k1-3d.md`
  - 行 K1c の場面（`space-3d`、エンジンのフレーム）: 仕様から軸の箱つきで描き、カメラを 300 フレームで 1 周させる。131,072 行の層で、箱の中の酔歩（`walk`）の 1 層と 4 層、x が箱の面を 1 行ごとに出入りする酔歩（`face`、どの線分も面で切る）、半分の行が箱の中にある一様な乱数（`half`、ほとんどの線分がパネルと面を横切る）を測り、CPU 時間と GPU 時間の和の p95 を 16.7 ms と比べる
  - 結果（行 K1c、2026-12-23、ほかのプロセスが 6〜15 コアを使う機械）: 線の記録をワーカーに分ける前は、和の p95 が、4 層で 25.9〜27.2 ms、`half` で 25.0〜25.3 ms、`face` で 15.9 ms（1 回は 17.4 ms）だった。Issue #843 の決定 1 のとおりワーカーに分けた後は、4 層で 13.1〜13.3 ms、`half` で 13.3〜13.5 ms、`face` で 8.6〜9.4 ms、1 層の `walk` で 7.9〜8.1 ms になり、これらは 16.7 ms に入る。破線の 4 層は 28.7〜34.5 ms で超え、混んだ機械では、実線の 4 層と、`Group` で 9 系列に分けた 4 層も超える回がある（最大 17.8 ms と 18.9 ms）。破線は行 K1d でワーカーに分け、ほかの 2 つは空いた機械で測り直して、行 K1d で扱いを決める。印の 4 層は分けていないので 17.3 ms だった。`docs/benchmarks/k1-3d.md`
  - パスごとの時間（線の `TestWrite`、行 K1c で測る）: 被覆・色・0 に戻す・深度のパスの p50 と、フレームごとの分布。試作で原因をたどっていない 2 つ（深度の検査つきの被覆のパスが深度なしの 1.4〜2.4 倍かかること、色と 0 のパスのフレームごとの値が 0.2 ms 未満と 0.2〜0.83 ms の 2 つの群に分かれること。ADR 0004 の「たどっていないもの」の 1 と 2）が、131,072 行の場面でも出るかを見て、記録に書く。結果（行 K1c）: 深度を検査する被覆のパスは深度なしの 2.9〜3.5 倍かかり、131,072 行でも重い。色と 0 のパスは 2 つの群に分かれなかった。出力と検査のどちらが重いかは分けていない
  - ヒットテスト: 回転を止めた後のホバーの `HitTest` の p99 を、層が 1・2・4 つ（131,072 行ずつ）で、要件 P-5 の 1 ms と比べる
  - 確保: どの場面も定常で 0 B（不変条件 3）
- **End-to-end**（`benchmarks/HyperPlot.E2E`、NativeAOT、行 S2）: ヘッドレス描画で、表示の範囲の列を台本どおりに流し、フレームの CPU 時間（段ごと）・GPU 時間（`LastFrameTime`）・アロケーション・メモリを測る。入力のモデル（行 I1）とホバー（行 I2b）はまだないので、ズームとパンは表示の範囲の列で表す: 全体からの拡大（各段で 2 倍、全体の 100 万分の 1 まで）、拡大の各段でのパン、全体へ戻る、で約 600 フレーム。P-1 の p95 は、台本を 2 回以上続けて流した 1,200 フレーム以上（最初の 30 フレームは捨てる）から取る。GPU 時間はクロックの段で動くので、少ないフレームの p95 は段の一時の値になりうる（`.cursor/rules/bench.mdc`、R2 の記録）。1 フレームは `samples/BillionSeries` と同じ手順（`PlotWorkerPool.Extract` → 画素へ写す → `RenderList` → `IGpuBackend.Draw`）で、描画先は 1,920 × 1,080。ホバーの場面（要件 P-6）は、行 I2b で足す。ヒットテストの時間（要件 P-5）は、行 I2a が「ヒットテスト（行 I2a）」の項で測る（Issue #337 の決定 1・10）
  - **P-1 の判定**: 1 系列（1e9 点の `float` のメモリマップ、X は `UniformColumn`、ピラミッドは構築済み、ファイルはページキャッシュに載った状態）で、フレームの CPU 時間と GPU 時間のそれぞれの p95 を 8 ms と比べる。4 系列と 16 系列は、目標なしの参考として記録する
  - **満たさないとき**: CPU のプロファイル（`.agents/skills/cpu-profile`）で段と関数の内訳を測る。p95 が 8 ms を超えたら、PR の前に、直し方の選択肢と推奨をオーナーに出す（`.cursor/rules/consent.mdc`）。設計に関わる直しは S2 の中で黙って入れない。「1 系列を画素列の範囲で分けるか」（§5.5.1）の判断の材料も、この内訳から出す
  - **WPF のホスト（行 W1a、Issue #282）**: 1,920 × 1,080 の描画先を共有テクスチャへ写す GPU の時間（`D3D11SharedSurface.Present` の前後のタイムスタンプのクエリ、p95）を、参照機の GPU と WARP で測る。読み出しの経路の 1 フレーム（`D3D11ReadbackSurface` の写しと `TryRead`、`WriteableBitmap` への写し）の CPU 時間も記録する。`samples/WpfPlot` の 1e7 点の時系列で、`CompositionTarget.Rendering` の 1 回の CPU 時間（JIT）も記録する
  - **暫定のフレーム（行 W1b1、Issue #291）**: 1e9 点のピラミッドを作る間に、`PlotEngine.RenderFrame` が待たずに描く暫定のフレームの CPU 時間と確保を、作り終えた後のフレーム（全体表示のパン）と比べる。1 度目の構築と、列全体を `Invalidate` した 2 度目の構築の両方。NativeAOT、1,920 × 1,080、ワーカーの数を変えた比べつき。記録は `docs/benchmarks/w1b1-provisional.md`
  - **層を作る段（行 W1b2、Issue #308）**: 1e9 点の列の `Stat.Bin()` を置いてから最初のフレームまでの CPU 時間を、main（作り終えるまで待つ）と比べ、作る間のフレームの中央値と p95 も記録する。NativeAOT、1,920 × 1,080、メモリマップの `float`（ページキャッシュに載っている）、main と交互に 3 回。記録は `docs/benchmarks/w1b2-making.md`
  - **ホバー（行 I2b、Issue #347 の決定 5）**: マウスだけのフレームの CPU 時間と GPU 時間を、要件 P-6（p95 で 2 ms 以下）と比べ、main の全部を描き直すフレームとも比べる。NativeAOT、1,920 × 1,080、ハードウェア、1e9 点の `float` の系列 1 本と 4 本（メモリマップ、ページキャッシュに載っている）。記録は `docs/benchmarks/i2b-hover.md`。End-to-end の場面（`benchmarks/HyperPlot.E2E`）にも、ホバーの台本を足す
    - 場面: 全体表示で、入力の台本どおりにマウスを 300 フレーム動かす（`HoverTool` の既定の形）
    - 方法: 1 フレームの CPU 時間（`RenderFrame`）と GPU 時間（`LastFrameTime`）の p50 と p95。行 I2b の実装は、CPU 時間に移動の `OnPointer`（ヒットテスト）も含めた。main と比べる全部を描き直すフレームは、移動なしで `RenderFrame` だけを呼ぶ場面（`--hover-whole`）で、main にない API を使わないので、同じファイルを main で発行できる
    - 結果（行 I2b の実装）: 固定なしで、マウスだけのフレームの p95 は CPU 0.72 ms 以下、GPU 1.03 ms 以下（1 本と 4 本）。詳しくは記録のファイル
  - **ヒットテスト（行 I2a、Issue #337 の決定 10）**: 1 回の `HitTest` の CPU 時間を、要件 P-5（1e9 点で p99 1 ms 以下）と比べる。main にこの API はないので、比べるのは要件の値。NativeAOT、1,920 × 1,080、1e9 点の `float` の系列 1 本と 4 本（メモリマップ、ページキャッシュに載っている）。記録は `docs/benchmarks/i2a-hittest.md`
    - 場面: 全体表示と、ズームした表示（1 画素に数点）
    - 方法: シードつきの 1,000 か所のカーソル（パネルの中の一様な位置と、系列 0 の線の上。線の上は `XY` の重い場合）で、`X` と `XY` のそれぞれについて、1 回の p50 と p99
  - **要素のヒットテスト（行 I2c、Issue #355 の決定 9）**: 1 回の `HitTest` の CPU 時間を、要件 P-5（1e9 点で p99 1 ms 以下）と比べる。比べるのは要件の値（main は要素の層に答えない）。NativeAOT、1,920 × 1,080。記録は `docs/benchmarks/i2c-hittest.md`
    - 場面: 数の x の棒 1e9 行（`float` のメモリマップ）、カテゴリの棒 1e9 行（100 カテゴリと、band が 1 画素未満になる 1e5 カテゴリ）、数の x の積み上げの棒（4 群。行 I2c の実装は 1e8 行で測った: 1e9 行では積み上げの表と元の列が参照機のメモリ 48 GB に収まらない。探索は群ごとに数の x の棒と同じで、行の数には対数でしか依らない）、矩形 131,072 要素。全体表示とズームした表示
    - 方法: I2a と同じく、シードつきの 1,000 か所のカーソル（パネルの中の一様な位置と、棒の上の端）で、`X` と `XY` のそれぞれについて、1 回の p50 と p99
    - 行 I2c の実装は、パネルの中の一様な位置だけで測った。棒の上の端は、要素の層では重い場合にならない: 数の x の棒の `XY` は、窓ごとにピラミッドの極値で 1 本だけを見るので、カーソルの y によらない（線の `XY` のように、カーソルの y を横切る点を降りて探さない）
    - 結果（行 I2c の実装）: どの場面も p99 は 1 ms を下回った。最も重いのは矩形で p99 0.56 ms 以下。矩形は、x の範囲で退けられるものを `Vector<double>` の幅でまとめて飛ばして、要件の内に入った。詳しくは記録のファイル
  - **選択（行 I3a、Issue #364 の決定 12）**: NativeAOT、1,920 × 1,080、ハードウェア、1e9 点の `float` の系列 1 本と 4 本（メモリマップ、ページキャッシュに載っている）。記録は `docs/benchmarks/i3a-selection.md`
    - X の範囲の行の区間: `SelectedRowsAsync` が区間を返すまでの CPU 時間（シードつきの 1,000 の範囲、p50 と p99）。ヒットテストと同じ UI のスレッドの問い合わせなので、要件 P-5（p99 で 1 ms 以下）と比べる
    - 矩形のビット列: ワーカーがビット列を作り終えるまでの時間（1 本と 4 本、ワーカーの数は既定）。要件に数はないので記録だけで、行 B1 のピラミッドを作る時間（1e9 点）と並べて読む
    - 強調したマウスだけのフレーム: 選択を置いたままマウスを 300 フレーム動かす、行 I2b のホバーの場面と同じ方法で、要件 P-6（p95 で 2 ms 以下）と比べる
    - 結果（行 I3a の実装）: X の範囲の区間は p99 0.0055 ms 以下、強調したマウスだけのフレームの p95 は CPU 1.45 ms 以下・GPU 1.06 ms 以下で、どちらも要件の内。矩形のビット列は 1e9 点で 1 本 1.6〜1.9 秒、4 本 6.3〜7.5 秒（行ごとに値を 1 つずつ読むので、チャンクをまとめて読むピラミッドを作る時間の約 4 倍）
  - **リンク（行 I3b、Issue #373 の決定 7）**: NativeAOT、1,920 × 1,080、ハードウェア、4 つのプロットの図（2 × 2）で、各プロットに 1e9 点の `float` の系列 1 本（メモリマップ、ページキャッシュに載っている）。記録は `docs/benchmarks/i3b-links.md`
    - ビューのリンク: 4 つを `View` でリンクし、1 つのプロットで行 I1a の対話の台本（ホイールの拡大 60 回とパン 300 フレーム）を流す。1 フレームの CPU 時間と GPU 時間の p95 を、要件 P-1（8 ms）と比べる
    - カーソルのリンク: 4 つを `Cursor` でリンクし、行 I2b のホバーの場面と同じくマウスを 300 フレーム動かす。マウスだけのフレームの p95 を要件 P-6（2 ms）と比べ、メンバーごとの `HitTest` の時間を内訳として記録する
    - 結果（行 I3b の実装）: ビューのリンクのフレームの p95 は CPU 2.3〜2.9 ms・GPU 0.79 ms、カーソルのリンクのマウスだけのフレームの p95 は CPU 0.22 ms 以下・GPU 0.20 ms 以下で、どちらも要件の内。カーソルはリンクのない同じ場面より約 0.1 ms 長く（メンバーのクロスヘアと印）、メンバーの `HitTest` は p99 0.0035 ms 以下。温まった後の確保は 0 B（ビューの 56 B は `Lock` を初めて待つときの分）。詳しくは記録のファイル
  - **注釈（行 I4a、Issue #382 の決定 15）**: NativeAOT、1,920 × 1,080、ハードウェア。記録は `docs/benchmarks/i4a-annotations.md`
    - ヒットテスト: ドラッグできる注釈 1,024 個（4 種を同じ数、パネルに一様に置く）の上で、シードつきの 1,000 か所の `HitArea` の 1 回の CPU 時間の p50 と p99 を、要件 P-5（p99 1 ms 以下）と比べる
    - ドラッグのフレーム: 1e9 点の線（行 B1 の材料）の上で、注釈 1 つを 300 フレームドラッグする。1 フレームの CPU 時間と GPU 時間の p95 を、要件 P-1（8 ms）と比べる（ドラッグの間は全部を描き直す、§5.4）
    - 結果（行 I4a の実装）: ヒットテストは p99 0.023 ms 以下、ドラッグのフレームの p95 は CPU 0.44 ms 以下・GPU 0.24 ms 以下で、どちらも要件の内。ドラッグの間は全部を描き直すが、注釈の変化は「記録」の段だけを走らせ、取り出しをし直さないので軽い。ドラッグの確保は 0 B。詳しくは記録のファイル
  - **計測（行 I4b、Issue #390 の決定 12）**: NativeAOT、1,920 × 1,080、ハードウェア、1e9 点の `float` の系列 1 本と 4 本（メモリマップ、ページキャッシュに載っている）。記録は `docs/benchmarks/i4b-measurement.md`
    - 統計の問い合わせ: シードつきの 1,000 の x の範囲（両端が一様）で、`Statistics` の 1 回の CPU 時間の p50 と p99 を、要件 P-5（p99 1 ms 以下）と比べる
    - ピラミッドの構築: バケットの和を足したピラミッドの構築の時間と記憶を、main と交互に 3 回比べる（行 B1 と同じ材料）
    - マウスだけのフレーム: 範囲の計測を置いたまま、行 I2b のホバーの場面と同じ台本でマウスを動かし、p95 を要件 P-6（2 ms 以下）と比べる
    - 結果（行 I4b の実装）: 統計の問い合わせの p99 は 1 本 0.033 ms 以下・4 本 0.27 ms 以下、範囲の計測を置いたマウスだけのフレームの p95 は CPU 0.14 ms 以下で、どちらも要件の内、確保は 0 B。ピラミッドの構築の時間は main と同じ幅で、大きさは列の 0.049 % 増えた。最初は範囲にまるごと含まれるチャンクごとにピラミッドを降りて p99 が 4 本で 6.7 ms あり、まるごとのチャンクはチャンクの統計だけを読む 1 つの走査に直した。詳しくは記録のファイル
  - **ラスタのミップマップ（行 W1b3、Issue #314 の決定 7）**: 2 万 × 2 万の `float` のラスタ（1.6 GB、メモリマップ）で、2 つの場面を main（更新を待つ）と比べる。NativeAOT、1,920 × 1,080、main と交互に 3 回。記録は `docs/benchmarks/w1b3-mipmap.md`
    - 最初の構築: 仕様を置いてから最初のフレームまでの CPU 時間と、作る間のフレームの中央値と p95
    - 列全体を `Invalidate` した後: 更新の間のフレームの中央値と p95 と、1 フレームの転送量（決定 2・3 で 0 になる）
  - **対話（行 I1a、Issue #266）**: 1 系列（P-1 の判定と同じ 1e9 点、ピラミッドは構築済み）を `PlotEngine` に置き、入力の台本（§6.6。全体表示からホイールで 1 目盛りずつ 60 回の拡大を 16.7 ms おきに、続けて左ドラッグで 300 フレームのパン）を偽の時刻で流し、1 フレームごとに `RenderFrame` を呼ぶ。NativeAOT の Release、1,920 × 1,080、3 回。1 フレームの CPU 時間と GPU 時間の p95（P-1 の 8 ms と比べる）、1 フレームの確保（0 B、行 I1c の後）、入力 1 つの処理の時間（`OnWheel`・`OnPointer` の中、フレームとは別）を記録する。アニメーション（150 ms）の間のフレームも数える
  - **カテゴリのワーカーの仕事（行 G7b・R3e1、Issue #798 の決定 1）**: NativeAOT の Release で、行 G7b のカテゴリごとの最小・最大の仕事と、行 R3e1 のカテゴリの x の line・step のセルの仕事を測る。1 回の仕事の始めから終わりまでの時間と、使ったコアの数を記録する。大きさは 1e7・1e8・1e9 行（ネイティブの `float` の y）× 1e4・1e6・2^24 カテゴリで、部分の形の前（チャンクごとの配列）と後を、同じ 1 回の計測の中で交互に並べる（Issue #798 の決定 7）。前の形は、ワーカーごとのチャンクの配列が空きのメモリに収まる大きさだけ測る（2^24 カテゴリのセルは 1 本のワーカーで 1 GiB）。部分を合わせる時間（O(N + 部分の数 × セルの数) の 2 つ目の項）を、なめる時間と分けて、最小・最大の仕事は 1e9 行・2^24 カテゴリで、セルの仕事は 1e8 行・2^24 カテゴリで記録する（PR #820 のレビュー）。どちらも部分は 1 つなので、合わせるのは 2^24 セルを 1 回である。セルの仕事の 1e9 行・2^24 カテゴリは、参照機（48 GB。ほかのエージェントと分け合い、空きは 15〜19 GB ほど）のメモリに収まらない（`OutOfMemoryException`、`docs/benchmarks/r3e1-categorical-x.md`）。1e7 行・1e4 カテゴリは、前の形と後の形を交互に 20 回ずつ測って中央値で比べる。後の形がそれでも前の形より遅く、差が 1 回ごとのばらつきより大きければ、新しい形の限界として、数を添えて記録に書く（Issue #798 の決定 8・10。測った結果は、最小・最大の仕事が中央値で 1.3 ms 遅く、セルの仕事の差はばらつきの中だった）。記録は `docs/benchmarks/r3e1-categorical-x.md`。前の形のセルの仕事は、1e9 行・1e6 カテゴリで 45.9 秒だった

計測のデータは、`HyperPlot.DataPath` の生成器がシードから作り、ファイルに置く（リポジトリの外、`.cursor/rules/bench.mdc`）。生成器はファイルをバッファなし（`FILE_FLAG_NO_BUFFERING`）で書き、ページキャッシュに載る前の状態を、管理者権限も再起動もなしに作る。行 B1 の試作（Issue #26）では、2 GiB のファイルをメモリマップで 4 KiB ごとに読んだ速さは、バッファなしで書いた直後の 1 回目で 1.9〜2.1 GB/s、2 回目で 4.4 GB/s だった。通常の書き込みの直後は 1 回目から 4.1〜4.6 GB/s で、キャッシュに載っていたファイルもバッファなしで書き直すと 1 回目は 1.9〜2.1 GB/s に戻った。バッファなしの書き込みは冷やす手段で、冷えたことを確かめる手段ではない。計測の前にファイルを読んで確かめると、その読みがページをキャッシュに載せる。そこで、冷えた場面は同じ場面を続けて 2 回測り、1 回目（冷）と 2 回目（温）の比で確かめる。比が場面ごとに決めた下限に届かない 1 回目は、冷えていなかったとして数えず、数えなかった回数も記録する。試作の値は、4 KiB ごとに順に読む、OS の先読みが効く読み方のもので、冷と温を見分けられることの根拠である。2 MB おきに読む「冷えた 1 フレーム」の時間の予想には使えない。結果は `docs/benchmarks/` に行ごとに記録する。

## 10. テスト

| 層 | 内容 |
| --- | --- |
| Core の単体 | 列・統計・LOD・M4（総当たりの結果と、乱数のデータで比べる。NaN を含み、チャンクとバケットの境界をまたぎ、すべての水準にわたるズームで、M4 の点の位置と値が総当たりと一致することを確かめる）・スケール・目盛り・配置・ツールの状態機械 |
| 描画 IR のスナップショット | 仕様と入力から作った `RenderList` をテキストに書き出して比べる。GPU なしで動く |
| WARP のゴールデン画像 | ヘッドレス描画を WARP で行い、`HyperPlot.Testing` の `GoldenImage` で基準の画像と比べる（許容差つき、§10.1）。Windows のみ |
| インタラクションの再生 | 入力の列と偽の時刻を流し、ビュー・選択・イベントを確かめる |
| ワーカーとピラミッド（C2） | 構築中の問い合わせが `IsProvisional` を返し、`Completion` の後は同じ問い合わせが暫定でなく総当たりと一致する。構築中の `Invalidate` で世代が進んだチャンクが作り直され、`IsComplete` が偽から真になる。`Fault` は構築中に失敗させたチャンクで立ち、`Completion` がその例外で終わり、そのチャンクが要求で再び積まれない。構築中のピラミッドとプールの `Dispose`（残った仕事の `Fault`）。ワーカーを起こし続けながらプールを破棄しても、どの破棄もすべてのワーカーを終えて戻る（4 本のプールで 2,000 回、Issue #260）。seqlock は書き手 1 つと読み手数本で数百回繰り返し、読んだ結果が「暫定」か「総当たりと一致」のどちらかで、途中の値がない。要求したチャンクが位置の順より先にできる。§3.3 の状態の表の許す遷移をすべてと、許さない遷移を 1 つ試す。暫定の経路は統計を計算しない（統計のないチャンクを問い合わせても、その統計が計算されないことを internal の `TryGetStoredStats` で見る）。統計もないチャンクだけの区間の `GetMinMax` は `Count` 0 で暫定。まばらな NaN で `Count` が総当たりと一致し、生データを読む数が両端の 63 要素ずつまで（テスト用のストレージの読み出しの記録で数える）。統計もないチャンクだけに当たった列は first / last だけを書き、`Connect` でも未構築のチャンクでは境界の要素を使う。統計と水準 1 の 1 回の走査は、別々のカーネルの結果と値が同じ（`Sum` はビットまで）（長さ 1〜70 と端数のバケット、NaN・整列・1 か所の減少・符号つきの 0 と無限大）。統計のないチャンクを作ると、その統計が列に保存され、列が自分で計算した統計と一致する。構築中の `Invalidate` の後、保存される統計は 2 回目の構築のものである。テストは自分のスレッドを持つ `PlotWorkerPool` を作り、`Completion` を上限つきの watchdog で待ってから片付ける |
| D3D11 とヘッドレス（R1） | WARP のデバイスで、Windows でだけ回す（`tests/HyperPlot.Rendering.D3D11.Tests`）。`Clear` の後の `ReadPixels` が、前乗算と戻しの整数の式（§5.2）から求めた値とちょうど一致する（不透明・透明・半透明の色、戻しが半分になる `Color(43, 43, 43, 6)`、1 × 1・奇数の幅・16,384 の幅）。`Create(useWarp: true)` の `IsWarp` が真。2 回目からの `ReadPixels` は確保しない。幅と高さの範囲の外・短い `destination`・`Depth` が `None` でない記述が、§5.2 の例外を投げる。差し込み口で 4 つの喪失の HRESULT と理由を返させると、その呼び出しが `GpuDeviceLostException` を投げ、`RemovedReason` が差し込んだ理由と一致する（理由が `S_OK` なら受けた HRESULT）。`EndFrame` の検査で、塗りつぶしだけのフレームの喪失が見える。次の `BeginFrame` で作り直された描画先は、直後の `ReadPixels` が 0 で、塗りつぶしと readback ができる。喪失の状態の `CreateRenderTarget` が作り直しを先に行い、`EndFrame` は何もしない。作り直しの失敗は `InvalidOperationException` で喪失のままになり、次の `BeginFrame` で使えるに戻る。差し込み口でデバイスの作成を失敗させると、`Create` が `InvalidOperationException`（`HResult` つき）を投げる。描画先が 2 つあるときの喪失で、両方が作り直される。破棄の後の呼び出しは `ObjectDisposedException`（バックエンドの破棄で、残った描画先も）、`Shared` の `Dispose` は何もしない。`WritePng(null)` は `ArgumentNullException`。PNG は、書き手と別に書いた復号器（`HyperPlot.Testing` の internal、§10.1。`IDAT` をつないで `ZLibStream` で展開し、CRC32 は別に書く）で読み戻し、チャンクの並び・CRC・`sRGB`・`gAMA`・`cHRM`・画素が `ReadPixels` と一致する。64 KiB を超える画像で `IDAT` が複数になる。`HeadlessRenderer.Dispose` の後も `backend` が使える |
| 折れ線（R2） | WARP で描いて読み戻し、CPU の基準（画素の中心で、折れ線全体のカプセルと破線までの最小の距離から §5.3 の覆う割合を求め、背景の上に 8 ビットで合成したもの）と各チャネル 1 以内で一致する: 太さ 0.25・0.5・1・1.5・3、端数の位置、水平・垂直・斜め、鋭い折り返しの結合（半透明と不透明のどちらも、結合が二重に濃くならない）、M4 の 1 画素列に 4 点の折れ線、破線（結合をまたいで続く、ずれ、`On` 0 の点の列）。太さ 0 は何も描かない。点が 0 個と 1 個（NaN で区切られて 1 点だけ残る形を含む）は何も描かず、長さ 0 の線分は円を描く。端の丸と縁の帯にも色が乗り、次の折れ線に値が残らない（同じ場所に色の違う 2 本を続けて描く）。NaN と ±∞ の点で折れ線が切れ、破線の累計が 0 に戻る。別のバックエンドの描画先への `Draw` は `ArgumentException`。切り抜きの外に描かない。§5.1 の引数の例外。温まった後の記録と描画（`Clear` → `DrawPolyline` 16 本 → `Draw`）が確保しない。喪失の後に、パイプラインと中間テクスチャが作り直されて同じ画素を描く。生成物の SHA-256 が今の HLSL と一致する（Core のテスト、両 OS） |
| 系列ごとの並列（S1） | `PlotWorkerPool.Extract` の各系列の結果が、同じ系列の `M4.Extract` と点まで同じ（等間隔の X と保存された X、`Break` と `Connect`、系列 1・4・16）。温まった後の `Extract` が確保しない。全部のワーカーをチャンクの構築で止めても、呼び出し側だけで全系列が終わる。ワーカーがフレームの仕事をチャンクより先に取る（チャンクの仕事を積んだまま、フレームの仕事が先に終わる）。1 つの系列が投げると、ほかの系列の結果は残り、最も小さい番号の失敗の例外が投げ直され、`GetError` がその系列で非 null。ワーカーのスレッドからの `Extract` は `InvalidOperationException`。§5.5.1 の引数の例外（増加していない境界・有限でない境界・2 個より少ない境界は、系列の失敗でなく `Extract` の `ArgumentException`）。2 つのバッチを 2 つのスレッドから同時に `Extract` しても、それぞれの結果が `M4.Extract` と同じ。`Extract` の途中でプールを破棄しても全系列が終わり、次の `Extract` は `ObjectDisposedException`。サンプル（`HelloPlot`）は NativeAOT で発行して警告 0、実行して PNG を書く |
| フレームと GPU 時間（S2） | WARP で: `FrameScope` を入れ子にすると、いちばん外だけがフレームを数え、中の `Clear`・`Draw` は外のフレームの一部になる。外のフレームなしの `Draw` は自分で 1 つのフレームになる。外のスコープを中より先に閉じると中も閉じる。閉じたトークン・`default` の `FrameScope`・2 度目の `Dispose` は何もしない（例外を投げない）。中で開いたフレームの途中の喪失（差し込み口）の後も入れ子が残らず、次の `BeginFrame` がいちばん外として番号を振る。外のフレームの途中で喪失し、中の `Clear` が作り直してから外を閉じても、`LastFrameTime` にそのフレームの番号は現れず、例外も起きない。`ReadPixels` を呼ばずに `Draw` だけを続けても、数フレームのうちに `LastFrameTime` が null でなくなり、番号は増え、閉じたフレームより先にならず、時間は 0 より大きい。閉じるときは GPU を待たない（クエリの輪が埋まっていれば、そのフレームを測らずに進み、輪が空いたら埋まっていた 128 フレームの時間が順に届く）。GPU がフレームを 64 フレーム後に終えるときも（差し込み口で、64 フレーム後まで読めないことにする）、どのフレームも番号の順に測る。古いフレームのクエリが読めない間は、新しいフレームの時間も届かない（差し込み口で 1 フレームだけ止める）。GPU の時計が乱れた組は時間を持たず、輪を空ける（差し込み口で乱れたことにする。WARP は乱れない）。喪失の後もクエリが作り直されて時間が届く。温まった後のフレームが確保しない |
| 画像の比較（S3） | `tests/HyperPlot.Testing.Tests`（両 OS、GPU なし）で、作った画像を使って: 差がちょうど `Channel` の画素は超えず、`Channel` + 1 で超える（R・G・B・A のそれぞれで）。超えた画素の数がちょうど `Pixels` なら合い、1 つ多いと合わない。`MaxDelta` と最初の位置（行の順）が正しく、`Tolerance` が渡したものである。`Exact` は 1 の差でも合わない。負の許容差・長さの合わない配列・1 未満の幅と高さ・null の引数が §10.1 の例外を投げる。基準のファイルがないと実際の画像だけを書いて投げ、基準は作られない。大きさの違う基準で両方の大きさを書いて投げる。合わないと `actual` と `diff` の PNG を書き、`diff` の超えた画素が赤、それ以外が基準の灰色である。`HYPERPLOT_UPDATE_GOLDEN=1` で基準が書き直されて合い、`0` や空では書き直さない。復号器が §7.5 の書き手の画像を画素まで読み戻し、ほかのカラータイプ・インターレース・フィルタ 0 以外・CRC の不一致・短いファイルを `InvalidDataException` にする。WARP で（D3D11 のテスト）: §10.1 の 2 場面が基準の PNG と合う |
| 仕様とコンパイル（G1） | 表: `Col<T>` が `Column<T>` と、`T` が `double` の `UniformColumn` を返し、ほかの型と知らない名前と大文字小文字の違う名前を `ArgumentException` にする。`Add` の null・空・重なる名前、`Build` の長さの違い、`Build` の後のビルダ、`ColumnRef` の等しさ（同じ表と位置、別の表は違う）、`default` の参照。仕様: `Id` が作るときと `with` のたびに新しく振られ、すべて違う。ビルダ: 別の表と `default` の参照、Y が `UniformColumn`、`configure` が 1 回だけ呼ばれる、`Build` の後、レイヤー 0 個。linear: 学習した domain がすべてのレイヤーの和（`Column<T>` は NaN を除いた統計、`UniformColumn` は最初と最後）、長さ 0 の列、NaN でない値なし（[0, 1]）、すべて同じ値（± 0.5）、+∞ か −∞ を含む列（列の名前を書いた `InvalidOperationException`。明示の domain なら描ける。幅が `double` に収まらない列は G2 の行の「範囲の幅」）、明示の domain、`WithDomain` の NaN・無限大・min ≥ max。コンパイル（仕様を直接作って）: Y が `UniformColumn`、単調でない X（`InvalidOperationException`）、別の表の列、`ScaleX` か `ScaleY` が null、写しのコンストラクタで派生した知らない `LayerSpec` と `ScaleSpec`（型の名前を書いた `ArgumentException`）、外れた `Domain` と `Style`、x の domain が狭すぎて境界が増加しない（`WithDomain(0.5, 0.5 + 1e-14)` を幅 1,000 で。原点は 0 で、0.5 の ulp は 2^−53（約 1.1e-16）なので、境界の間隔 1e-17 では隣り合う境界が同じ値になる。行 D2 の前の値 `WithDomain(1e15, 1e15 + 0.25)` は、原点 1e15 と差 0〜0.25 になって描ける）。描く（WARP）: 2 つのレイヤー（`UniformColumn` の X と保存された X、NaN の切れ目、破線）のプロットの画素が、同じ境界と写し方で `M4Batch` と `RenderList` を手で組んで描いた画素と一致し、ゴールデン画像（§10.1）と合う。差分（数え口）: 同じ仕様の描き直しはピラミッド 0・M4 0・記録 0、見た目だけはピラミッド 0・M4 0・記録 1、domain だけはピラミッド 0・M4 1・記録 1、Y の列の差し替えはその列のピラミッドだけ 1 つで古いものが解放される、レイヤーを足すと新しい列の分だけ、同じ Y の列の 2 つのレイヤーはピラミッド 1 つ、レイヤー 0 個はピラミッド 0・M4 1・記録 1 で折れ線を記録せず、前の仕様のピラミッドを解放する。待ち: ピラミッドの構築を止めたプールで `Render` が構築の終わりまで戻らず、戻った画像が止めないときと同じ。描いた後に Y の列を書き換えて `Invalidate` すると、次の `Render` が作り直しを待ち、書き換えた値で描く（止めずに描いた画像と同じ）。X の `Column<T>` を `Invalidate` しても同じ。M4 がピラミッドを読む途中で Y の列を書き換えて `Invalidate` すると、次の同じ仕様の `Render` が引き直し、書き換えた値で描く。チャンクの読み出しを失敗させると、`Render` がその例外をそのまま投げ、暫定の画像を描かない。`WhenComplete`（Core）: 完全なピラミッドで終わった `Task`、`Invalidate` の後に古いチャンクだけが作り直されて終わる、呼ぶ前に `Fault` があるときその例外で終わった `Task`、待つ間の失敗でその例外、`Dispose` で `ObjectDisposedException`、2 回の呼び出しが同じ `Task`。`Dispose` がピラミッドを解放する。温まった後、同じ仕様の `Render` が確保しない |
| スケールの空間の精度（D2） | R-6: 2026 年の .NET のティックの `Column<long>` の X と、ns・Unix 起点の `Column<long>` の X、整数の `UniformColumn`（2026 年のティックの開始値、刻み 10）で、全体の表示から、表示範囲がデータの 1 単位を幅 1,920 いっぱいに広げるところまでの各段で、境界の差が狭義に増加し、M4 の点が総当たり（`Int128` の正確な差を 1 回丸めた値で判定）と位置・値・役割まで一致し、画素の位置が理想の値（正確な差から倍精度で計算した値）と一致する。差 d: `long.MaxValue` と `long.MinValue` の値を反対の端の原点で引いて例外にならず、単調非減少のまま。`float`・`double`・`double` の `UniformColumn` で、原点 0 の結果が D2 の前と点まで同じ。Y: 2026 年のティックの近くで 1 ずつ変わる `long` の Y の M4 の Y が、Y の原点からの正確な差。原点の付け直し（`ScaleRange` の関数）: 下端の差が (−0.5, 0)・[−1, −0.5]・−1 より小さい値・[0, 1)・大きい正の値で、付け直した後の下端の差が [0, 1) にあり、付け直す前と後の位置（原点 + 差を `Int128` と分数で正確に比べた値）の違いが §3.6 の上限の中にある。d ∈ (−0.5, 0) の −0.3 で丸まること、ほかの範囲で下端がビットまで同じこと、上端の差が結果の 1 ulp の半分以下だけ動き、原点が上がるときは動かず、原点が下がる 0.5 + 2^−53 と 2^53 以上の 2^60 + 1024 で動くこと。`long` の範囲に収める端（`long.MinValue` の近くと、`double` の −1e300）。整数の列: `Column.UniformInteger` の `step` が 0 以下と、最後の値が `long` に入らない長さで `ArgumentOutOfRangeException`、`IsInteger`、`Col<long>` が参照を返し `Col<double>` が `ArgumentException`、`double` の `UniformColumn` は逆。`TryGetInteger` が整数の列で真と正確な開始値と刻み（2^53 を超える開始値で、`start + i * step` が `long` の値と一致）を返し、`double` の列で偽と 0 と 0 を返す。`double` の列の d: 原点が 2^53 を超えるとき、点のずれが ulp(o)/2 以下で、総当たりが同じ式の値と一致する。学習（コンパイル）: `long` の列の domain の原点が min そのもので、上端の差が `max − min` の正確な値。整数の列だけの和は `long` で、`double` の列が混ざると `double` で比べる。値が 1 つの `long` の列で原点が v − 1、差が 0.5 と 1.5。`PlotWorkerPool.Extract` の各系列の結果が、同じ原点の `M4.Extract` と点まで同じ。温まった後、原点の違う x の domain の切り替えでも確保しない。原点を `long` に収めた範囲（Issue #403）: `double` の列の [−8e307, 8e307] の y の domain で、原点が `long.MinValue`、下端と上端の差が −8e307 と 8e307、パンとズームの付け直しで原点と差が変わらず（ビットまで）、点の画素・目盛り・ヒットテストの値が、原点 0 の `double` で計算した値と一致する。下端が −9.22e18 の近く（`long` の内と外）と 9.22e18 の近くの両方 |
| 位置のスケール（G2） | 変換: log・symlog（C = 1 と 0.5）・pow（k = 2 と 0.5）の `Forward` と `Inverse` が式の値で、互いの逆（往復の差が、log と symlog は max(|v|, C) の ulp で 2 + ln 10 · |f(v)|、pow は |v| の ulp で 2 + 1/k 以内）。並べた乱数の値（負・0・正、0 の近くの ±1e-9 を含む）で狭義に単調増加。symlog と pow は 0 で連続。log の 0 は −∞、負は NaN。作り方の口: `Symlog` と `Pow` の 0・負・NaN・∞、`Time` の名前のない単位、`Transform(null)`。`WithDomain`: log の min ≤ 0、transform の端の `Forward` が有限でない、time の min ≥ max。time の `DateTime` の domain が外向きに丸まる（ms の単位で 5 ティック余る端の下端は ⌊⌋、上端は ⌈⌉。1969 年の日時でも下端が −∞ へ丸まる）、ns で 2300 年が `ArgumentOutOfRangeException`、`Kind` が違っても同じ値。コンパイル: 写しのコンストラクタで派生した知らない `ScaleSpec`（型の名前）、`with` で入れた範囲の外の `Domain`（種類ごと）、time のスケールの列が `double`（列の名前と種類）。学習: log の学習した端が 0 以下で列の名前と値を書いた `InvalidOperationException`、値が 1 つ（log の 0.3 で [log10 0.3 ± 0.5]）と値なし（log で 1〜10）をスケールの空間で、zero（linear・symlog・pow で学習した domain が 0 を含み、明示の domain は変わらない。整数の列は `long` で。値が 1 つの v = 5 で [0, 5]、v = 0 で [−0.5, 0.5]）。描く（記録が、同じ変換で手で組んだ M4 と `RenderList` と一致）: log の y、0 をまたぐ symlog の y、sqrt と pow 2 の y、ns と ticks の time の x（同じ `long` の列を linear で描いた画素と同じ）、利用者の `IScale`（log2）の x、log の 0 以下の値と利用者の変換が NaN を返す値で線が切れる（1 画素列に −5 と正の値が混ざる場面で、M4 がデータの単位で選んだ min の −5 が落ち、その列の正の値の min が描かれないことを固定する）、reverse の x と y、clamp の x と y（domain の外の点と `Before`・`After` が端に寄る）。非線形の境界: `Scale.Log().WithDomain(1, 1 + 1e-13)` を幅 1,000 で（log の空間の境界は増加するが、10^s に戻すと重なる）`ArgumentException`。差分: `Reverse` か `Clamp` だけでピラミッド 0・M4 0・記録 1、スケールの種類・`Zero`・`IScale` の参照の変化で 0・1・1。`IScale` が投げた例外が `Render` からそのまま出る。描く（WARP）: log の y と time の x の線のプロットのゴールデン画像。温まった後、log・symlog・pow の x で、domain を与えた同じ仕様の描き直しと domain の切り替えが確保しない（symlog と pow はスケールが変換を 1 つ持ち、検査も描画も作り直さない）。利用者の変換の与えた domain の検査は、同じノードの描き直しでは `Forward` を呼ばない。範囲の幅（§4.8、Issue #403）: 端が有限で幅が `double` に収まらない範囲（[−`double.MaxValue`, `double.MaxValue`]、[−1e308, 1e308]）で、linear の `WithDomain` と `with` の `Domain` が `ArgumentException`、k = 1 の pow の `WithDomain` と、変換した幅が ∞ になる利用者の変換が `ArgumentException`。学習: 両端を値に持つ列で、x と y の主、二次、色、大きさのスケールが列の名前と両端を書いた `InvalidOperationException` で層を失敗にし、`RenderFrame` は投げない。幅が `double.MaxValue` ちょうどに近い有限の範囲（[−8e307, 8e307]）は受ける。境界の式: x の domain [−8e307, 8e307] と y の domain [−8e307, 8e307] で、W + 1 個の x の境界と H + 1 個の y の境界が狭義に増加し、点の画素が、正確な値（分数で計算した (d − 下端) / 幅 · W）と 1e-9 画素以内で一致する。幅が `double.MaxValue` から 1 ulp 以内の domain（[0, `double.MaxValue`] と [0, `double.MaxValue` の 1 つ下の `double`]）の x と y で、境界がすべて有限で狭義に増加し、最後の境界（k = W と k = H）が上端の差に等しい。待たないエンジンで、列・面の基線・変換で写した両端のそれぞれから幅が `double` を超える層が失敗し（`WorkFailed` が 1 回）、`RenderFrame` は投げず、ほかの層の範囲で学ぶ。domain の外へ `double.MaxValue` より離れた点が、パネルの外の有限な画素（t ≈ −4.0）に写り、線はパネルで切られて描かれる。X のヒットでは、点の層はその点に答えず、線はカーソルの x に最も近い行を有限な距離で返す（§6.3 の `HitMode`）。あふれない差の割合と写像が、元の式とビットまで同じ（乱数の 10 万件） |
| テキスト（T1） | 偽のバックエンド（Core と D3D11 のテストに置く `ITextBackend`。グリフの番号から決まる矩形のカバレッジを返し、整形は 1 文字 1 グリフで送り幅が一定。D3D11 のテストは、internal の `D3D11Backend.CreateForTest` に、偽の `ITextBackend` で作った `TextEngine` を渡す差し込み口で使う）で: 横 3 通り × 縦 4 通りの揃え・回転 3 通り・2 行と 3 行の束・1/4 画素の 4 段の置き場所が、CPU の基準（同じ式で画素を求める）と WARP で一致する。折れ線と文字列を交互に記録した順のとおりに重なる。切り抜きが文字列に当たる。アトラス: 2 回の `Draw` で違うグリフを使い、3 回目で頁を満たすと、最後に使われた番号の小さい棚から空けて、今の `Draw` のグリフは動かさない、空けたグリフを次に使うときラスタライズし直す、今の `Draw` のグリフだけで満ちるとき頁を足す、9 頁要るとき `InvalidOperationException`、グリフの間の 1 画素の空き、書き換えた矩形だけを送る、喪失の後に CPU の頁から作り直して同じ画素。整形のキャッシュ: 同じ文字列で `Shape` を 2 回呼ばない、`MeasureText` で測った文字列を同じバックエンドの `Draw` が整形し直さない、2 つの `HeadlessRenderer` が同じバックエンドで 1 つのキャッシュを使う、ロケールの違いでは整形し直す、4,097 個目で最も古い項目を捨てる、色・揃え・回転の違いでは整形し直さない。`DrawText` の引数（null・空・有限でない位置・大きさ 0 と 512 を超える値と NaN・空のフォント名・名前のない列挙値）。`MeasureText` が `ShapedText.Metrics` を返し、フレームを開かず、`DrawText` と同じ引数で同じ例外を投げる。`ShapedText` のコンストラクタが配列を写す（渡した配列を後で書き換えても変わらない）。ゴールデン画像: 偽のバックエンドの場面 1 枚（揃えと回転と複数行）。DirectWrite（WARP、画素でなく性質で）: 末尾に空白のない 1 行の送り幅の和が `IDWriteTextLayout::GetMetrics` の `width` と一致し、末尾に空白のある 1 行の幅が `widthIncludingTrailingWhitespace` と一致する、アラビア語の文字列で最初の文字のグリフが行の右端にある、日本語（"日本語"）が Segoe UI からのフォールバックで描け、カバレッジがある、グレースケールのカバレッジが 0 と 255 以外の値を持つ、位置 0 と 0.25 のカバレッジが違う、太字の和が細字より大きい、見つからないフォント名でも描ける、"日本語" を ja-jp と zh-cn で整形するとフェイスの番号が違う（漢字に別のフォントが当たる）、`\n` で 2 行になり高さが 1 行のほぼ 2 倍。`IDWriteTextRenderer` のコールバックが例外を投げずに `E_FAIL` を返し、`Draw` が戻った後に、差し込み口で投げさせたその例外がそのまま出る。`CoInitialize` を呼ばないテストのスレッドで整形とラスタライズが動く。確保: 温まった後、同じ 100 個のラベルを毎フレーム記録して描いても確保しない（偽のバックエンドと DirectWrite の両方）。NativeAOT: `HelloPlot` の見出しが描ける（COM のコールバックが NativeAOT で動く） |
| Geom（G4） | ビルダ（Core）: Geom ごとに、別の表と `default` の参照、`Column<T>` が要るチャネルの `UniformColumn`、`Baseline` の NaN と ∞、`Width` の 0・負・NaN、`CapWidth` の負と NaN、configure の線の §5.1 の例外、`Custom(null)` と `new CustomLayerSpec(null)` の `ArgumentNullException`。`RuleLayerSpec` の X と Y の両方と両方とも `default` がコンパイルで `ArgumentException`。`LineBuilder.Label` と `LineLayerSpec.Label` が基底の `Label` に入る。学習: Geom ごとに、domain が §4.2 のチャネルの和（Area と Bar は `Baseline` を含み、Bar の x は幅の半分ずつ広がる、縦の Rule は x だけ、横の Rule は y だけ）。`IGeom.Learn` の `AddX`・`AddY` が和に入り、`long` の範囲が正確で、何も足さなければ寄与せず、有限でない値と min > max が `ArgumentException`。記録（Core、`RenderList` を手で組んだものと比べる）: step の 3 つの `Mode` の点。M4 で間引いた階段が、間引かない階段と画素列ごとの縦の幅で同じ。area の台形が、点のない列で斜め、点のある列で平ら（上が max(左右の辺の値, 列の max, `Baseline`)、下が min(…)）、線が `Baseline` をまたぐ列で縁が交わる。log の y と既定の `Baseline` 0 の area と bar が、パネルの下端まで塗る（reverse で上端）。平らな列の塗りの線からのはみ出しが、隣り合う線分の傾き × 1 画素以内。band の上が YMax の max、下が YMin の min。bar が 4W 以下で棒ごと、4W を超えて画素列ごとの max と min。bar の幅の既定（`UniformColumn` の刻み × 0.9、保存された列の平均の間隔 × 0.9、要素 1 つで 0.9）。errorbar が 4W 以下で端の幅 `CapWidth` · s、`CapWidth` 0 で端なし、4W を超えて画素列ごとで端なし。縦と横の rule が 4W（4H）以下で線ごと、超えて要素のある列（行）ごと。segment と rect が 131,072 ちょうどで描き、1 つ多いと要素の数と上限を書いた `InvalidOperationException`（小さいパネルでも同じ上限）。どの Geom も、写した値が有限でない端の要素を描かない（log の x で 0 以下に写る bar の端を含む）。横の rule の Y が減ると `InvalidOperationException`。新しい Geom のチャネルが time のスケールで `long` の日時の列でないと、列の名前と種類を書いた `ArgumentException`。rect の角が reverse と log でも左上になる。segment・rule・errorbar がレイヤーごとに NaN で区切った 1 本の折れ線。`IGeom`: `Learn` が学ぶたびに 1 回、`Record` が記録するたびに 1 回、同じ仕様の描き直しで 0 回。`Record` の外の `GeomFrame` が `InvalidOperationException`。`Record` の中の `SetClip` が後のレイヤーの切り抜きを変えない。投げた例外が `Render` からそのまま出る。`GeomFrame` の `PixelX`・`PixelY` が、同じスケールの線の点の画素と一致する（linear・log・reverse・clamp、`long` の 2026 年のティックで正確、有限でない写しで NaN）。凡例: 塗りの Geom が塗りの色の正方形、線の Geom が線の見本、`CustomLayerSpec` が黒の太さ 1。差分（数え口）: チャネルの参照でピラミッドと M4、`Baseline` と `Width` で M4 1、`Fill`・`Outline`・`Style`・`Mode`・`CapWidth`・`Label` で M4 0・記録 1。座標: cartesian の 4×4 の変換で写した線が、行 G3 までの式と同じ値（G1・G2・G3 のテストとゴールデン画像が変わらない）。列の台形（WARP）: CPU の基準（§5.1 の積分を数値で細かく求め、背景の上に 8 ビットで合成したもの）と各チャネル 1 以内で一致する（斜めの上と下の縁、1 画素の行を何本もまたぐ縁、1 画素より細い列、縁が交わる蝶ネクタイの形で 2 つの三角を塗る）。座標が有限でない台形と Left ≥ Right の台形を描かない、切り抜き、温まった後の記録と描画が確保しない、喪失の後に同じ画素。確保: 温まった後、Geom ごとに同じ仕様の描き直しが確保しない。ゴールデン画像: §10.1 の場面 (8) と (9)。サンプル（`SpecPlot`）の 3 枚目の Geom の画像を NativeAOT で書く |
| 線の結合と端（R4） | 記録（Core）: `LineStyle` の既定（丸・丸・4）と `default(LineStyle)` が R2 と同じ記録になる。部品の数（run の内側の点ごとに結合 1 つ、ほぼ直線の結合は作らない、run の両端の端。2 点の run が並ぶ折れ線で 2S。破線の区間の端は記録しない）、`MiterLimit` の前後で `Miter` と `Bevel` が切り替わる（1 / cos(θ / 2) がちょうど上限の角を含む）、折り返しで `Bevel`、長さ 0 の線分を飛ばして向きを決める、長さ 0 だけの run（円・軸にそろった正方形・なし）、NaN の切れ目の両側の端、結合の点の累計の長さがオンの区間の内側のときだけ結合を作り、区間がちょうど結合で終わると端になる。`LineDash.Of` の 1〜8 個、奇数個の繰り返し（3 個から 6 個に）、0 個と 9 個以上と繰り返して 8 を超える場合の `ArgumentOutOfRangeException`、`default(LineDash)` と負の区間と `Period` 0 と `Offset` の NaN、`Miter` のときの `MiterLimit` の 1 未満と NaN と、丸のときの 0 を見ないこと、名前のない `Join` と `Cap`。`LineDash` が区間の値で等しい。`LineBuilder` の `Dash(LineDash.Of(…))`・`Join`・`Cap`・`MiterLimit` が仕様に入り（`Dash(null)` が破線を消す）、§4.8 の差分で記録 1。倍率 1.5 で 8 区間とずれが 1.5 倍になり、`MiterLimit` は変わらない。温まった後の記録が確保しない。描画（WARP）: CPU の基準（同じ 32 点の並びで、部品の内側の判定から立つビットを数え、背景の上に 8 ビットで合成したもの）と、各画素で立ったビットの数が一致し（合成した後に各チャネル 1 以内。暗い色を明るい背景に重ねる場面では、1 点の違いが約 8 段の差になる。点の位置は、基準も同じ並びを使うので見ない）、各チャネル 1 以内: 3 つの結合 × 3 つの端（太さ 6 の 3 本の折れ線）、マイターの上限の前後の鋭い角、折り返し、長さ 0 の線分と長さ 0 だけの run、結合をまたぐ 8 区間の破線、区間がちょうど結合で終わる場面、`On` 0 の点の列（円・正方形・なし）、太さ 0.5、半透明の線の自分との重なりが 1 回だけ塗られる。真の面積（細かい格子の数え上げ）との差が、§5.3 に書いた上限以内。その場面に、固定の 32 点の並びで差が最も出る浅い縁（傾き 1/5 付近とその鏡の向きの、太さ 1 の直線）を含める。丸の線の画素が R2 の基準のまま。外接矩形がマイターの先と四角の端を含み、次の折れ線に値が残らない。中間テクスチャが丸でない線を描くまで作られず、喪失の後に作り直されて同じ画素を描く。温まった後の記録と描画が確保しない。ゴールデン画像: §10.1 の場面 (10) |
| 座標系の flip（G10） | 仕様（Core）: `PlotSpec.Coord` の既定が `Coord.Cartesian()` で、今の画像と同じ記録になる。`PlotBuilder.Coord(null)` と `with { Coord = null! }` で作った仕様の描画が `ArgumentNullException`。差分: flip の変化で配置 1・M4 1・記録 1、同じ仕様の描き直しで 0。記録（Core）: 正方形のパネル（W = H、軸なしのテーマ）で、flip ありで `ScaleX` と `ScaleY` の両方を reverse にした記録のデータの部分（折れ線の点、矩形、台形とその向き、切り抜き）が、flip なしの記録の x と y を入れ替えたものになる（画面の y は下向きなので、flip だけの記録は入れ替えたものをパネルの中心で点対称に写したものになり、入れ替えだけとは一致しない。両軸の reverse でその反転が消える。PR #137 のレビュー）。線・step（3 つの `Mode`）・area・band・bar（4W 以下と超える場合）・errorbar（同じ）・縦と横の rule（同じ）・rect・segment・`IGeom`（`Map` と `PixelX`・`PixelY` と `Flipped`）のそれぞれで。flip の M4 の境界が H + 1 本。配置: flip で左の帯が x の目盛り、下の帯が y の目盛り、x を先に選ぶ（x のラベルの幅が W を決める）、軸のタイトルの位置と回転。目盛りの間隔は画面の向きで、flip で左の x の目盛りが `TickSpacingY` とラベルの高さと H で、下の y の目盛りが `TickSpacingX` とラベルの幅と W で選ばれる（PR #142 のレビュー）。列の台形（WARP）: `ColumnAxis.Horizontal` の台形が、CPU の基準（`Vertical` の基準の x と y を入れ替えたもの）と各チャネル 1 以内で一致する。名前のない `ColumnAxis`（2）で `DrawColumns` が `ArgumentOutOfRangeException`。確保: 温まった後、flip した仕様の描き直しが確保しない。ゴールデン画像: §10.1 の場面 (11) |
| 座標系の polar（G11） | 仕様（Core）: `Coord.Polar` の既定（X・0・時計回り・0）と、範囲の外（`Start` が有限でない、`InnerRadius` が 0 未満か 1 以上、名前のない `Theta`）で `ArgumentOutOfRangeException`、`with` で作った同じ仕様の描画で `ArgumentException`。差分: 種類・`Theta`・`InnerRadius` の変化で配置 1・M4 1・記録 1、`Start`・`Clockwise` の変化で配置 1・M4 0・記録 1、同じ仕様の描き直しで 0。記録（Core）: 伸ばした空間の画素から描画先への写しが、式（θ = σ · (`Start` + a / L · 2π)、r = r0 + c、点 = 中心 + r · (sin θ, −cos θ)）で作った基準と 1e-3 以内で一致する（theta = x と y、時計回りと反時計回り、`Start` 0 と π / 2、`InnerRadius` 0 と 0.4、reverse）。theta = x の M4 の境界が L + 1 本、theta = y が R − r0 + 1 本。折れ線の小片の数が §4.4 の n の式に等しく、どの小片も弦と極座標で線形の曲線のずれが 0.25 物理画素以下（小片の中の 16 点で測る）。theta = x の M4 の折れ線で、小片の数が線分の数の 2 倍以下。bar・rect・area・band が `DrawSectors` の台形として、層ごとに 1 回の呼び出しで記録され、area の台形の数が沿う向きの画素の数以下。`VRule` が放射線、`HRule` が同心円。`IGeom`: `Polar` が真、`PixelX`・`PixelY` が伸ばした空間の画素、`Map` が描画先の点、`Flipped` が偽。配置: 円の中心がパネルの中央、R が §4.6 の式、半径の軸が円の左（中心 − R − Θ）、theta のラベルが円の外の §4.6 の位置、一周の最後のラベルと放射線を描かない、theta の目盛りが `TickSpacingX`、半径が `TickSpacingY`、Θ が最後の G を含み、`ShowAxes` が偽なら Θ0 と Θ が 0（R = ⌊min(W, H) / 2⌋）。theta の重なりの値: ラベルの大きさが幅と高さの大きい方、最後から最初へのすき間も測る、一周の端では測らない。R − r0 が 1 未満の描画先で背景だけ（例外にしない）。切り抜き: データの層がパネルの矩形で切り抜かれ、clamp しない domain の外の値が円の外へ出る。半径の domain の下端を割る線が内側の縁で切れて中心をまたがず（穴があれば切れ目の間が描かれない）、rect と area が内側の縁より内を塗らず、theta = x と y の台形が c ≥ 0 の部分を覆い、`Map` が c < 0 で NaN。極座標の台形: 32 点と、円と画素の正方形が重なる面積との差が 0.112 以内（半径 0.5〜600 を走査、§5.3）。極座標の台形（WARP）: `DrawSectors` が、同じ 32 点で、呼び出しの台形の和集合に入る点を数える CPU の基準と各チャネル 1 以内で一致する（扇、輪の一部、縁の傾いた台形、12 時をまたぐもの、内と外が入れ替わるもの、切り抜き）。隣り合う台形の境の画素が 1 回だけ塗られる（area の台形を 1 回の呼び出しで描き、不透明の色で背景が透けず、半透明の色で境の画素が台形の内部と同じ色）。別の呼び出しの重なりは 2 回塗られる（2 回の合成がそれぞれ 8 ビットに丸まるので、基準と各チャネル 2 以内）。記録（Core）: 台形が π / 16 以下の小片に切られ、縁の半径が切れ目で線形、辺の向きが倍精度の (sin θ, −cos θ)。小片の四角が、小片の点を √2 / 2 だけ動かしたものを含む（ランダムな 2,000 個）。続く 2 回の呼び出しが別々の段になる。描かないもの（有限でない、From ≥ To、To − From > 2π）。確保: 温まった後、polar の仕様の描き直しと `DrawSectors` の記録と描画が確保しない。ゴールデン画像: §10.1 の場面 (12) |
| 色とパレット（G7a） | 仕様（Core）: `StrokeSpec` の既定（色なし・太さ 1・丸・丸・4）。`Palette` の 0 色で `ArgumentException`、範囲の外の添字で `ArgumentOutOfRangeException`、中身が同じなら等しく、ハッシュも同じ。`Palettes` の 7 つと `Colors` の 148 色が §4.1 の出どころの値と一致する（テストは出どころの 16 進の文字列から作った表と比べる）。`with` で null のパレットを入れたテーマで `ArgumentNullException`。記録（Core）: 色を指定していない i 番目の層の線と `Outline` が `Palette[i mod Count]`（不透明）、area・band の塗りがアルファ 128、bar・rect が不透明。色を指定した層は指定の色で、ほかの層の色を変えない（層 0 に色を指定しても、層 1 は `Palette[1]`）。層の数がパレットより多いと巡回する。`GeomFrame.SeriesColor` がその層の色。凡例の見本が決めた色（独自 Geom は系列の色の太さ 1）。差分: パレットだけの変化で配置 1・M4 0・記録 1。確保: 温まった後、色を指定しない仕様の描き直しが確保しない。ゴールデン画像: §10.1 の場面の基準が変わらない（どの場面も色を指定している） |
| カテゴリと band（G7b） | 列（Core）: `Column.Categorical` の名前の昇順と与えた順、並びにない値・名前の null・空・重複で `ArgumentException`、値の null が −1、`DataTable.Cat` の名前違い・数の列で `ArgumentException`。スケール（Core）: `Scale.Band` の既定（0.1・0.05・0.5）と範囲の外で `ArgumentOutOfRangeException`、`with` の範囲の外で `ArgumentException`。写像: band の始まりと幅が §4.2 の式（d3 の band の値、n = 1・3・12、余白 0 と既定、`Align` 0・0.5・1、`Reverse`）と 1e-9 以内で一致。検査: 違う並びの 2 層、band に数の列、連続にカテゴリの列、line にカテゴリの列、y にカテゴリの列、`Width` を与えたカテゴリの bar で `ArgumentException`。記録（Core）: カテゴリごとに根元から最大と最小までの棒（1 カテゴリに 3 行、上と下にまたがるもの、NaN と欠けを含む）、使われないカテゴリの band が空いたまま、band の幅が 1 画素未満で画素列ごとにまとまり、矩形の数が画素列の 2 倍以下で、まとめた最小・最大がカテゴリの並びから CPU で数えた基準と一致（ピラミッドの水準をまたぐ区間を含む）。flip と polar（theta = x と y）で、伸ばした空間の band。`GeomFrame.BandX`・`BandWidth` が写像の値で、x が band でなければ `InvalidOperationException`。軸: カテゴリごとに band の真ん中の目盛り、ラベルが重なる幅で k 個おき（k は §4.6 の手順の値で、同じ長さの名前なら間が 0.5 em 以上になる最小）、グリッドと目盛りもラベルのあるカテゴリだけ、`Reverse` で順が逆。1e5 カテゴリで名前の長さが揃った固定の場面（640 × 360、`Theme.Light`）の配置で、測ったラベルの数（偽の `ITextBackend` が整形した異なる名前の数）が 3 × 出すラベルの数 + 3 以下で、同じ仕様の描き直しが確保しない。この場面は 2 度打ち切る: 最初の k は最初の組で（2 個）、次の k は最後のラベルが寄るので最後の組で（その k で出すラベルをすべて）。測る数は 3 つの項（打ち切った 2 つの k と選んだ k）の和で、この場面では 2 + 12 + 9 から、3 度測る最初のラベルの 2 回を引いた 21 個（整形のキャッシュが同じ名前を 1 回にする）。上限 3 × 出すラベルの数 + 3（ここで 30）は、項ごとに出すラベルの数 + 1 を見込んだもので、次の k で出すラベルが選んだ k の数より少し多いこと（12 と 9）を含む（行 G3b、PR #181 のレビュー）。x が band のとき `PixelX`・`Map` が `InvalidOperationException`、横の rule と独自 Geom が置ける。差分: 列の変化でデータの段、余白でスケールの段、`Reverse`・`Title` で配置 1・M4 0・記録 1。ワーカー: カテゴリごとの最小・最大とその上のピラミッドが CPU で数えた基準と一致し、Y の版が変わったら作り直す。部分の数は、部分の和の 268,435,456 B（256 MiB） とカテゴリの数とチャンクの数から §5.5.3 の「なめ方」の式で決まり（1 つ、2 つ、プールのワーカーの数、チャンクの数で抑えた数。Issue #798 の決定 4）、部分の数を 1・2・3・8 にした仕事の結果がどれも同じで基準と一致する（同じ値の最小と最大が部分の境をまたぐ場面と、チャンクを取れずに部分を作らない仕事を含む。決定 7）。部分の並びの始まりが 64 B に揃う（Issue #798 の決定 1）。確保: 温まった後、カテゴリの bar の描き直しが確保しない。ゴールデン画像: §10.1 の場面 (13) |
| 色のチャネルと色のスケール（G7c） | 仕様（Core）: `Scale.Ordinal`・`Sequential`・`Diverging` の既定（テーマのパレット、viridis と linear、RdBu と null の中点）、`Diverging` の有限でない `mid` で `ArgumentOutOfRangeException`。`ColorMap` の 1 色以下で `ArgumentException`、範囲の外の添字で `ArgumentOutOfRangeException`、中身の等しさ。`PlotBuilder.ScaleColor(null)` で `ArgumentNullException`。テーマの `ColorBarThickness`・`ColorBarLength` の 0・負・NaN・∞ で、メンバーの名前を書いた `ArgumentException`（色の項がないプロットでも）。写像の値: 12 の写像の 256 色が、matplotlib の表から作った基準（`_cm_listed.py` の値と、`_cm.py` の色の並びを 256 段に線形に補間した値を、⌊v · 255⌋ でバイトに）とバイトまで一致（基準の表をテストのデータに持ち、出どころと版を書く）。`Map` の位置が ⌊t · 256⌋ で、t = 1 で 255、t < 0 と t > 1 で端、NaN で透明。2 色の `ColorMap` が 256 段の線形の補間。チャネルの検査（Core）: 別の表と `default` の参照、長さ違い、M4 の Geom・rule・segment・errorbar に数の列、独自 Geom、定数の色との 4 つの組、線の Geom の `FillBy`、257 カテゴリ、カテゴリの x の bar を色で分けた nk × nx が 2^24 を 1 つ超えて（ちょうどは通る）、ordinal に数の列、sequential と diverging にカテゴリの列、違う並びのカテゴリの 2 層、domain の外の中点で `ArgumentException`。記録（Core、`RenderList` を手で組んだものと比べる）: カテゴリで分けた line・step・area・band・bar・errorbar・rule・segment・rect が、カテゴリごとに行を抜き出した層を `Palette[i mod n]` の色で並べて描いたものと同じ記録（区間に並ぶカテゴリと混ざるカテゴリの両方、欠け（−1）の行、使われないカテゴリ、M4 の 4W を超える大きさで）。区間の系列の M4 が、区間を抜き出した列の M4 と同じ点（区間の端の `Before`・`After` を含む）。area の `FillBy` と `ColorBy` が塗りと縁を別の列で分ける。連続の色の rect と数の x の bar が、要素ごとに §4.2 の式の色（sequential の linear・log・reverse、diverging の両側と中点ちょうど、domain の外の端の色、NaN の要素を描かない）。数の x の bar が、見える棒が 4W を超えても要素ごとで、131,072 を 1 つ超えると `InvalidOperationException`（rect とカテゴリの x の bar は総数で）。カテゴリの x の bar を色のカテゴリで分けた最小・最大が CPU の基準と一致。層の数え方: 分けた層の後ろの層の系列の色が変わらない。凡例（Core、偽の `ITextBackend`）: カテゴリの行（タイトル、見本の形、カテゴリ名、番号の順）と、分けた層の `Label` の行がないこと。カラーバーの矩形の数が Lc で、長さが 100〜200 に収まり（低いパネルと高いパネル）、各行の色が行の中心の t の色、`Reverse` で色の並びが逆、目盛りが拡張アルゴリズムの値で、凡例の幅に入る。ワーカー: 区間を調べる仕事がカテゴリごとの最初・最後・数を CPU と同じに出し、列ごとに 1 回。集めた列が CPU で集めたものと一致し、Y の `Invalidate` で作り直す。要素ごとの色の列だけを `Invalidate` すると、色を学び直して記録し直す（PR #173 のレビュー）。差分: 色の列でデータの段、中のスケールの domain・`Mid` でスケールの段（M4 0）、`Palette`・`Map`・`Reverse`・`Title` で配置 1・M4 0・記録 1。確保: 温まった後、分けた層と連続の色の層の描き直しが確保しない。ゴールデン画像: §10.1 の場面 (14) と (15) |
| 端のラベル（G3b） | 配置（Core、偽の `ITextBackend`）: 下の軸の最初と最後のラベルが F の左右の端を越える幅で、ラベルの箱が F の端にそろい、越えないラベルは目盛りの中心のまま（寄せる量 0）。左の軸の上下の端も同じ。目盛りの線とグリッドは目盛りの位置のまま、パネルの矩形（`Left`・`Top`・`Width`・`Height`）は寄せる前と同じ。F より大きいラベルは軸の低い端の側にそろう。`Reverse`（左の軸の y を含む）・flip（左の軸が x で上下の端）で同じ規則。polar の軸は寄せない（ラベルの中心が目盛りの画素のまま）。F を限りにした帰結: タイトルのない左の軸で一番上の目盛りがパネルの上端にあるとき、そのラベルが h / 2 下へ寄る（描画先では切れていなかったもの）。band の軸（カテゴリの名前）でも寄せる。重なり: 寄せた後の箱で重なりの値を測る（中心の位置では重ならず、寄せると近づく 2 つのラベルで、重なりの値が寄せた後の d の値になる）。band の軸の k が寄せた後の箱で決まる（k₀ と跳ぶ k に寄せる量が入り、端のラベルを含む組で打ち切った後の k でその組が g 離れる）。確保: 寄せる場面の描き直しが確保しない。ゴールデン画像: §10.1 の場面 (13) の基準を書き直し、ほかの場面は変わらない |
| text の Geom（G8） | ビルダ（Core）: 4 つの多重定義それぞれで、別の表と `default` の参照で `ArgumentException`。`Size` の 0・負・NaN・∞・512 を超える値、`Offset` の NaN と ∞、`TextAlign`・`TextBaseline`・`TextRotation` の定義にない値で `ArgumentOutOfRangeException`。カテゴリのラベルに `Format` を与えて `ArgumentException`。仕様の既定（大きさ 12、中央・真ん中、ずらし 0、回転なし、色 null）。検査（Core、仕様を直接作る）: 同じ不正な値で同じ例外、`Size` 400 を倍率 1.5 で描くと層の番号と値を書いた `ArgumentException`（倍率 1 では描ける）、カテゴリの y、数の列の `ColorBy`、`FillBy`、`Color` と `ColorBy` の両方で `ArgumentException`。行の数が 4,096 で描け、4,097 で、行の数と上限を書いた `InvalidOperationException`（`ColorBy` で分けた層も分ける前の数で）。2 つの text の層の行の和が 4,097（2,048 と 2,049）で、層ごとの数と和を書いた同じ例外、和が 4,096 で描ける。書式: 既定の `"G6"`（1234567 → "1.23457E+06"、0.1、−0、整数の列の値）、利用者の書式の結果、偽を返す書式と `charsWritten` が 65 の書式で `InvalidOperationException`、書式が投げた例外がそのまま出る、0 文字のラベルを描かない。記録（Core、偽の `ITextBackend`）: 行ごとの `DrawText` の文字列と `Position` が §5.5.3 の式（揃えの横 3 × 縦 4、ずらし、回転 3 通りで、回した箱の揃えの点が基準点に来る、倍率 1.5）、カテゴリの x の band の真ん中（`Reverse` を含む）、カテゴリのラベルが列の名前の同じ参照、パネルの外の基準点と、NaN・log の 0 以下・欠けたカテゴリ（x・`Text`・`ColorBy`）・NaN の数のラベルの行を描かない、端のちょうど上の基準点を描く、色（定数、系列の色、`ColorBy` のカテゴリの色を、区間に並ぶカテゴリと混ざるカテゴリの両方で）、行の順（`ColorBy` ではカテゴリの番号の順、その中で行の順）。flip と polar で基準点が `GeomFrame.Map` の点で、文字を回さない。学習: domain が基準点の列の範囲で、ラベルの大きさによらない。文字列を作る時: `Text` の列を `Invalidate` すると数のラベルが新しい値になり、`Format` だけを変えた仕様で書き直し、同じデリゲートを持つ新しいノードでは書き直さない（確保 0）。差分: `Color`・`Size`・揃え・ずらし・回転・`Label`（凡例があるまま、同じ幅の文字に変える）で配置 1・M4 0・記録 1。凡例: 見本の「a」が層の色と `LegendSize` で見本の真ん中にあり、`ColorBy` でカテゴリの行の見本も「a」。整形のキャッシュ: 4,096 のラベルと軸と凡例の文字列（合わせて 4,096 を超える）を描いた 2 フレーム目に、整形を呼ばない（偽の `ITextBackend` で数える）。確保: 温まった後、4,096 のラベル（数とカテゴリ）の描き直しが確保しない。ゴールデン画像: §10.1 の場面 (16) |
| ラスタと image の Geom（G9） | ラスタ（Core）: `Raster.Of` と `Raster.Rgba` の幅・高さ・`Values`・`IsRgba`、長さが幅 × 高さ（RGBA は 4 倍）で割り切れない列・幅 0 と負・null で、それぞれ `ArgumentException`・`ArgumentOutOfRangeException`・`ArgumentNullException`、`Invalidate(firstRow, rowCount)` が列の要素の範囲を書き換えたことにし、範囲の外で `ArgumentOutOfRangeException`。ミップマップ（Core、ワーカー）: 段 1 から上の各画素が 2 × 2 の平均（`float` の NaN を除く・4 つとも NaN で NaN、整数の丸め（ちょうど半分）、`long` の大きな値であふれない、RGBA は前乗算の平均）で、CPU で数えた基準と一致（奇数の幅と高さの端の画素、最上の段が 256 以下）。段 1 から上の要素の数が元の 1/3 未満。列の一部の `Invalidate` で、そのチャンクの行のタイルと上の段だけを作り直し（作り直したタイルの数を数える）、作り直した段が全体から作ったものと一致。ビルダ（Core）: `Extent` の NaN・∞・左右か上下の等しい値、`Opacity` の −0.1・1.1・NaN、定義にない `RasterOrigin`・`RasterInterpolation` で `ArgumentOutOfRangeException`、null の `raster` で `ArgumentNullException`。検査（Core、仕様を直接作る）: 同じ不正な値で同じ例外、polar、log の x と y、`ColorBy`・`FillBy`、ordinal の色のスケールと数のラスタ、`TransformScaleSpec` の色のスケールと数のラスタ、time の中のスケールと `long` でない数のラスタで `ArgumentException`。1 つのバックエンドで 65 個めの写像の数のラスタで `InvalidOperationException`。学習: x と y の domain が `Extent`（既定の (−0.5, 幅 − 0.5, −0.5, 高さ − 0.5)、裏返した `Extent`）、色の domain がラスタの列の範囲とほかの数の色の列の和。記録（Core、`DrawImage` の記録を読む）: 段の選び方（sx と sy の組で ℓ の境、拡大で段 0、最上の段で止まる）、見えるタイル（パンでパネルの外のタイルを記録しない、1,920 × 1,080 で 160 以下）、タイルの角が `Extent` と `Origin` と flip の写しの点、テクセルの範囲、送る予算（1 フレームの送る量が 4 MB 以下、置いていないタイルの所に上の段のタイルの範囲、最上の段は最初のフレームで置く、何フレームかで仮の描画がなくなる（エンジンでは、その間のフレームが暫定。PR #332））、ヘッドレスは最初の 1 回ですべて置く。常駐キャッシュ（Core）: 同じ記述子で同じ場所、帯の印か原点が変わると送り直す、予算を超えると最も古く使った場所を使い（今のフレームの場所は使わない）、喪失で記述子をすべて捨てて送り直す。GPU（D3D11、WARP）: nearest と bilinear の画素がシェーダの式を CPU で写した基準と一致（タイルの継ぎ目を含む）、数のタイルの色が `ColorMap.Map` と同じ添字（linear・log・symlog・pow、diverging の中点、domain の外の端の色、NaN の透明）、`Opacity`、RGBA の前乗算。差分: `Raster` の参照でデータの段、`Extent` でスケールの段、`Origin`・`Interpolation`・`Opacity`・`Label` で配置 1・M4 0・記録 1、列の版で学び直し。凡例: 数のラスタでカラーバー、RGBA でなし、`Label` の行なし。確保: 温まった後、見えるタイルを置いた後の描き直しとパンが確保しない。ゴールデン画像: §10.1 の場面 (17)・(18)・(19)。`Extent` の幅（Issue #403）: `Left` −`double.MaxValue`・`Right` `double.MaxValue` と、`Bottom`・`Top` の同じ組で、ビルダと仕様のコンパイルが `ArgumentOutOfRangeException` |
| Position（G5a） | 仕様（Core）: `Position.Dodge` の 0 以上 1 未満の外（負・1・NaN）で `ArgumentOutOfRangeException`、`Identity`・`Stack`・`Fill` が同じ値を返す、3 つのビルダの `Position(null)` で `ArgumentNullException`、`ErrorBar(CategoryRef, …)`・`VRule(CategoryRef, …)` の列の検査（`Bar(CategoryRef, …)` と同じ）。コンパイル: Position を取らない 9 つの Geom（line・step・band・rect・横の rule・segment・text・image・独自 Geom）それぞれに `Stack` と `Dodge`、area の `Dodge`、errorbar と縦の rule の `Stack` と `Fill`、数の x の errorbar と縦の rule の `Dodge`、連続の色の bar の `Stack`・`Fill`、0 でない `Baseline` の `Stack`・`Fill`（bar と area）、`with` で入れた範囲の外の `Padding`、写しのコンストラクタで派生した `PositionSpec` で、層の番号と種類を書いた `ArgumentException`。カテゴリの x の errorbar のセルの上限（65,536 × 256 = 2^24 は描き、65,537 × 256 は errorbar と積み上げた bar の両方で `ArgumentException`）。既定: 分けた bar と area は積み、分けない bar・area と分けた line は積まない（記録で見る）。積み上げ（記録の矩形と band の端を、CPU の基準と比べる）: カテゴリの x の基準は行を 1 本ずつ、カテゴリの番号の大きい方から正と負を別に積んだ矩形（ggplot2 の `pos_stack` と同じ数え方。同じセルに 3 行、NaN の行、番号 −1 の x と色の行、負の値、すべて 0 の x を含む）。`Fill` の正 0〜1・負 −1〜0、和が 0 の x の 0。数の x の bar の等しい x（`double` の X で 1 ulp 違う x は別の棒）。数の x の area の基準は、和集合の各点で、各系列を生のデータから直に線形に補間して（点が x の左右のどちらの値かを含めて）正と負に分けて足した値（併合を使わない）で、`SeriesStack` の P と N の列と比べる。系列の範囲の外の 0、範囲の端の縦の辺、系列の中の同じ x の 2 行、0 をまたぐ系列の正と負の段の境が 0 を通ること、x がそろう系列とずれる系列、積んだ area の `Outline` が段の外側の縁の 2 本だけであること。画素より多いカテゴリ（nx = 5,000、band が 1 画素未満）で、画素列ごとの段を、区間をなめた基準と比べる。dodge: カテゴリの x の bar・errorbar・縦の rule の場所（nk = 3 で値のない色の場所が空く、`Padding` 0.2、`Reverse` の band）、数の x の bar の式、band が 1 画素未満と 4W を超えた数の x で重ねて描くこと。カテゴリの x の errorbar のセルの最小と最大、縦の rule の行のあるカテゴリ（分けない層と分けた層）。学習: 積んだ y の範囲（正の累積の最大・負の累積の最小・0）、`Fill` の [0, 1] と [−1, 1]、`Dodge` の範囲の不変、log の y で 0 を含めない。flip と polar の記録（積み上げた bar の段の向き。polar では群ごとの色の形、数の値で塗る bar の要素ごとの色（行 G7c、Issue #208））。差分: `Stack`・`Fill` が関わる変化で作り直し、`Identity` と `Dodge` の間と `Padding` だけの変化で配置と記録だけ（ワーカーの仕事 0）。作り直し: Y の `Invalidate` の後の描画が新しい和を描く、色のカテゴリの列の差し替え（新しい計画と同じ記録）。温まった後の確保 0（積んだ bar と area、並べた bar と errorbar）。ミュータント: 積む順、正と負の分け、和が 0 の割り算、補間の端と 0 との交点、dodge の場所の式、band が 1 画素の境で、それぞれ 1 つ以上のテストが落ちる。描く（WARP）: 場面 (20)〜(24) |
| Stat（G5b） | 仕様（Core）: `Stat.Bin` の `maxBins` 0 と 10,001・`step` の 0・負・NaN・∞・`anchor` の NaN・∞・定義にない `StatOutput` で `ArgumentOutOfRangeException`、`SummaryOp.Quantile` の −0.01・1.01・NaN で `ArgumentOutOfRangeException`、`Custom(null)` と `Stat.Summary(null!, …)` で `ArgumentNullException`、`Stat.Count` が同じ値を返す、`Median` が `Quantile(0.5)` と等しい、4 つのビルダの列の検査。コンパイル: Geom と Stat の取らない組それぞれ（line・band・rect・rule・segment・text・image・独自 Geom の 3 つの Stat、カテゴリの x の bin、数の x の count と summary）、bin と count の層の `Y`、`YMin` と違う `YMax` の summary の errorbar、Stat のない層の `default` の `Y`、`with` で入れた範囲の外の `BinStatSpec`、Stat の層の数の `ColorBy`、bin の bar の null でない `Width` と、bin の bar と area の 0 でない `Baseline`、`Step` で割った区切りの数の 10,001、`StateLength` の 0 と 65、写しのコンストラクタで派生した `StatSpec`、quantile のメモリ（quantile 2 つで 32,768 セルは描き、32,769 は `ArgumentException`）、区切りの数 × 群の数の 131,072 と 131,073、`long` でない列の time の x の bin で、層の番号を書いた `ArgumentException`。bin: 区切りの端を、Vega の `bin.js` に同じ範囲と `maxbins` を与えた値（テストの表に写す）と比べる（範囲 [0, 97] と 10 で刻み 10、[0.013, 0.0871] と 10、[−3, 3] と 4、値が 1 つ、`Step` と `Anchor` を与えた場合）。区間の境の値（ちょうど端の値は右の区間、最大の値は最後の区間）、±∞ を含む列の区切りの範囲（有限の値の最小と最大）、刻み 0.1・0.3・0.7・0.007 の区切りの端ちょうどの値（割り算と端の丸めが違う値。端と比べて数える）、time の x の境に乗った最大の値（余分な区切りを作らない）、度数 0 の区切りの矩形を記録しない、log の x の密度の幅が log の単位（棒の面積の和が 1）、NaN と ±∞ と番号 −1 の群を数えない、群に共有する区切り、密度（度数 / (群の n · 幅)）、log の x の等しい log 幅、time の x の月の境（長さの違う区切り）。count: カテゴリごと、番号 −1 を数えない、色のセル。summary: 平均・最小・最大を CPU の値と、quantile（p = 0、0.25、0.5、0.9、1）を値を並べて type 7 の式で求めた値と、ビットまで比べる（同じ値の重なり、負と −0、NaN の行、値が 1 つと 2 つのセル、`float`・`double`・`long`・`int`・`byte` の列。radix select の段の数がそれぞれ違う）。`Custom` の `IStat`（平方和）、`IStat` の例外が `Render` から出る、ワーカーの数（1 と 4）で結果がビットまで同じ。Position: 積んだヒストグラムの矩形（群の順、fill、dodge）、積んだ bin の area。学習: bin の x が区切りの端から端まで、y が度数と 0。差分: Stat の引数の変化で作り直し、同じ値の新しいノードで何もしない、Y の `Invalidate` で作り直す。温まった後の確保 0（ヒストグラム、count、summary）。ミュータント: 区間の閉じ方、最後の区間、radix select の区間の選び方、type 7 の補間、密度の割る数、チャンクの組の合わせる順で、それぞれ 1 つ以上のテストが落ちる。描く（WARP）: 場面 (25)〜(29) |
| Stat（G5c） | 仕様（Core）: `Stat.Density` の `bandwidth` と `adjust` の 0・負・NaN・∞、`points` の 1 と 4,097、定義にない `StatOutput`、`Stat.Smooth` の `window` の 0・負・NaN・∞、`points` の 1 と 131,073、`Stat.Bin2D` の定義にない `StatOutput` で `ArgumentOutOfRangeException`、`Output` が `Density` の軸で `ArgumentException`、null の軸が `Stat.Bin()`、3 つのビルダの列の検査。コンパイル: Geom と Stat の取らない組それぞれ（bar・step の density と smooth、area の smooth、rect でない bin 2D、カテゴリの x の 3 つ）、density の層の `Y`、smooth の層の `default` の `Y`、Stat のない line の `default` の `Y`、Stat のない rect の `default` のチャネル、bin 2D の `default` の `XMin`・`YMin` と違う列の `XMax`・`YMax`、bin 2D の `Fill`・`ColorBy`・`FillBy`・`Stack` の `Position`、density の line と smooth の `Stack`、density の area の 0 でない `Baseline`、連続でない色のスケールの bin 2D、`with` で入れた範囲の外の 3 つの仕様、セルの数の 131,072（256 × 512）と 131,584（257 × 512。131,073 = 3 × 43,691 は、軸ごとの区切りの上限 10,000 の中では作れない）、`long` でない列の time の x の density と smooth と、time の y の bin 2D で、層の番号を書いた `ArgumentException`。density: R の `density()` の出力（R 4.4 以降（`old.coords = FALSE`）を `bw = "nrd0"` か数、`n`、`from` と `to` を最小と最大にして走らせ、R の版とともにテストの表に写す）と、点ごとに最大の密度の 1e-12 倍以内で比べる（正規分布に近い 1,000 値、2 つの山、値 2 つ、同じ値ばかり（sd と IQR が 0、最初の値の絶対値で、最初の値が 0 なら 1）、IQR だけが 0、`adjust` 2、`points` 600（格子 1,024）と 4,096、重なりのある値）。帯域幅が R の `bw.nrd0` と 1e-12 以内で一致。log の x の密度が log10 の値の R の出力と一致し、0 以下の値を含む log の x では、その値を n・平均・平方和・IQR の順位・配りのどれにも入れない（正の値だけの R の出力と一致）。範囲が帯域幅より極端に広い層（x が 0 と 511 · 2^40、帯域幅 0.001。to + 4h が丸めで to になり、最大の値が格子の最後の点 i = m − 1 に落ちる）で、両端の密度が核の頂の半分。範囲の幅 0 の層の [v − 3h, v + 3h]。自動の帯域幅で値 1 つの群を描かず、数の帯域幅で描く。`Count` が密度 × 群の値の数。群に共通の範囲（群の曲線の x が同じ）、積んだ density の area。smooth: 点ごとの窓の平均を、行を 1 つずつ見る総当たり（`decimal` で足す）と比べる（並んでいない x、NaN の y、±∞ の x、窓の端ちょうどの値は右の窓、行のない窓の NaN、log の x の窓、time の x の窓）。範囲が窓より極端に広い層（to + w / 2 が丸めで to になる）で、最大の値がどの窓にも入らず最後の点が NaN。帯域幅の自動は、チャンク 3 つにまたがる値（チャンクごとに平均が違う）で、手で求めた `bw.nrd0` と 1e-9 以内で一致（Chan の式で合わせる）。bin 2D: セルの数を総当たりと比べる（区切りの端ちょうどの値、片方が NaN の行、log の x、time の y）、軸の区切りが 1D の `Stat.Bin` の端と同じ、数 0 のセルを記録しない、密度の面積の和が 1、色の domain が描くセルの値の最小と最大、`Label` を与えた bin 2D の層でカラーバーが出て、層の行（ラベルの文字）が出ない。ワーカーの数（1 と 4）で結果がビットまで同じ（density の配りと平方和、smooth の和、bin 2D の数）。学習: density と smooth の x が範囲、density の y が 0 から、bin 2D の x と y が区切りの端。差分: 3 つの Stat の引数の変化で作り直し、同じ値の新しいノードで何もしない、Y の `Invalidate` で作り直す、y のスケールの空間の変化で bin 2D を作り直し、domain だけの変化で作り直さない。温まった後の確保 0（density、smooth、bin 2D）。ミュータント: 配りの最後の点（i = m − 1）、配りの重み f と 1 − f、帯域幅の min と落とし方（s と最初の値）、標準偏差の n − 1、Chan の式の交差項、窓の最後の端の閉じ方、区間の端の値の向き、セルの番号の x と y、密度の割る数、幅 0 の範囲の 3 h、`Count` の n_k で、それぞれ 1 つ以上のテストが落ちる。描く（WARP）: 場面 (30)〜(33) |
| 軸の置き場所と二次軸（G6a） | 仕様（Core）: `WithAxisSide` の定義にない値で `ArgumentOutOfRangeException`、`WithSecondaryAxis` の time のスケールで `ArgumentException`、null の scale で `ArgumentNullException`、`PlotBuilder.ScaleX2`・`ScaleY2` の null で `ArgumentNullException`、層のビルダの `SecondaryX`・`SecondaryY` が仕様に入る。コンパイル（`ArgumentException`）: `SecondaryY` の層と null の `ScaleY2`、層のない `ScaleY2`（x も同じ）、`ScaleY2` と主の `SecondaryAxis` の両方、主と同じ側の二次のスケール、x の `Left`・`Right` と y の `Top`・`Bottom`（`with` で入れたもの）、二次のスケールの `SecondaryAxis`、`with` で入れた time の主の `SecondaryAxis`、色のスケールの中のスケールの `Side` と `SecondaryAxis`、polar の `Side`・二次のスケール・変換の軸、カテゴリの x の層の `SecondaryX`、単調でない変換の軸（両端が戻らない）。端が 0 の domain の単調な変換（(v + 0.1) · 3）は通る。写す: `SecondaryY` の層の y の画素が `ScaleY2` の domain と変換（log の二次のスケールを含む）で写され、同じ列を主と二次に載せると domain の違いで画素が違う。`SecondaryX` の層の x の画素と M4 の画素列の境界が `ScaleX2` のもの（主と二次の x が同じ列で domain が違う場面で、境界の組が 2 つ）。すべての層が二次に載り、主に与えた domain がないとき `ArgumentException`、与えた domain があれば描く。学習: 二次の y の domain がそこに載る層だけから、主の y が載らない層だけから学ぶ（nice・zero・bar の基準線・Stat の派生の表・x を主から学ぶ `SecondaryY` だけの層を含む）。変換の軸: 目盛りの値が、主の domain の両端を写した範囲で拡張アルゴリズムが選ぶ値で、画素が逆の変換で戻して主で写した位置（増加と減少の変換、log の主、`Transform` が null の写しの軸で目盛りが主と同じ）、nice で広げない、グリッドが主の目盛りだけ。配置（偽の `ITextBackend` で、パネルの矩形が §4.6 の式の値）: 上の x の帯、右の y の帯と凡例の帯の順、上と右の両方、`ShowAxes` が偽、倍率 1.5。記録: 上の軸の線の中心・目盛りの向き・ラベルの揃え、右の軸の同じもの、右の軸のタイトルが `Clockwise90` で凡例の帯の左、上の軸のタイトルがタイトルの帯の下、端のラベルの寄せ（上は左右、右は上下）。flip: x の `Top` が右、y の `Right` が上に描かれる。差分: `SecondaryY` の変化でデータの段、`ScaleY2` の domain で「スケール」の段、`Side` と `SecondaryAxis` で「配置」の段（M4 は帯がパネルの幅を変えたときだけ）。確保: 温まった後、二次のスケールと変換の軸と上と右の軸の描き直しが確保しない（domain を交互に 2 つ）。差分の `SecondaryAxis`: 同じ `IScale` と同じ値の新しいノードで配置 0。プール（Core）: 組を並べて取り出す口（`ExtractTogether`）が、各組を自分の境界で取り出し（系列ごとに単独の M4 と同じ点）、系列のない組を飛ばし、すべてが終わった後に最初に失敗した組の例外を投げる。ミュータント: 二次の domain の学ぶ層の選び方、二次の層を写すスケール、M4 の境界の組の選び方、変換の軸の逆の変換、右の軸のラベルの揃え、上の帯の高さで、それぞれ 1 つ以上のテストが落ちる。描く（WARP）: 場面 (34)・(35)。band の主 x と `ScaleX2` の数の x の line が描け、band のカテゴリが主の層だけから（Issue #248） |
| ファセット（G6b） | 仕様（Core）: `Facet.Wrap` の `columns` の 0 と定義にない `scales`、`Facet.Grid` の両方 null、`default` の `by`、別の表の列（ビルダ）で例外。コンパイル（`ArgumentException`）: 数の列・別の表の列で分ける、`with` で入れた 0 の `ColumnCount`、257 枚のパネル（256 枚は描く）。並び: `n2mfrow` の列と行の数（n = 1〜13 と 30）、`ColumnCount` を与えた行の数、カテゴリの番号の順、行のないカテゴリを落とす（wrap と grid の行と列）、grid の行のないセルが空のパネル、grid の鍵の区間の表（組ごとの最初と最後の行と数、欠けの行がどのパネルにも入らない）と、同じ 2 つの列の差分での使い回し。区間のパネル（Issue #243）: bin・count・summary・density・smooth・bin 2D、stack と fill、色の分割（区間と混ざる色のカテゴリ）の層の記録が、そのパネルの行だけを持つ表の同じ層の記録と同じで、区間の外の行の値を変えても、区間の外に欠け（−1）の行を置いても結果が変わらない。区間の学習: 区間の系列の範囲がその区間の範囲（ピラミッドの Y、非減少の X と `UniformColumn` の両端、なめる rect の列と bar の x、Stat の x の区切りがパネルの区間の範囲）、欠けの行の値が domain に入らない、なめた範囲が同じ版で読み直されない（数えるテスト）。行を持たない層: image と custom の層がどのパネルにも描かれ、free のパネルの範囲に入る、mipmap が 1 つ。データ: 区間に並ぶカテゴリと混ざるカテゴリのパネルの M4 の点が、そのカテゴリの行だけの系列の M4 と同じ（区間の X はパネルごとに始まり直す）。軸の共有: `Fixed` で全パネルの domain が範囲の和、`FreeX`・`FreeY`・`Free` でその向きがパネルの範囲、与えた domain がどのパネルにも当たる、nice が共有で 1 回・free でパネルごと、band の x が `FreeX` でも列のカテゴリの全部。Stat: 共有の bin の区切りが全パネルで同じ、free の x でパネルごと、群が（パネル、色）。配置（偽の `ITextBackend` で §4.6 の式の値）: Wp と Hp、見出しの帯、共有の帯が格子に 1 つ、free の帯が行と列ごと（列の帯の幅がその列の最大）、⌊⌋ の余りが右と下、カラーバーの長さが格子の全体の高さ、上と右の軸で格子の両側に帯、隣にパネルのある軸の端のラベルがパネルの端 + G / 2 に収まる、小さすぎる描画先で背景だけ。記録: 共有の軸が外側のパネルだけ（wrap の欠けた行の上のパネルの x を含む）、free の軸がどのパネルにも、グリッドがパネルごと、見出しの文字と回転と位置、凡例が 1 つ、上の軸と見出しの順。flip と polar と行 G6a の二次の y（共有で右の列だけ、free でパネルごと）。差分: `Facet` の列でデータの段、`Scales` でスケールの段、`ColumnCount` で配置の段、同じ値の新しいノードで何もしない。確保: 温まった後、wrap と grid の描き直しが確保しない（y の domain を交互に 2 つ、仕様はフレームごとに新しいノードで作る）。ミュータント: `n2mfrow` の境（3・6・12）、区間の端の切り方（チャンクの中の最初と最後の行）、行のないカテゴリの落とし方、共有と free の学ぶパネル、外側のパネルの選び方、列の帯の最大で、それぞれ 1 つ以上のテストが落ちる。描く（WARP）: 場面 (36)・(37) |
| 複数のプロット（G6c） | 仕様（Core）: `Figure.Concat` の `columns` の 0、null の配列と要素、0 個と 257 個（256 個は通る）、`Figure.Grid` の `rows`・`columns` の 0、格子の外と重なるセル、`Figure.Cell` の負の位置と 0 のまたぎ、null の plot で例外。`HConcat` と `VConcat` が `Columns` の null と 1。コンパイル（`ArgumentException`）: `with` で入れた 0 の `Columns`（concat と grid）・0 の `Rows`・0 の `RowSpan` と `ColumnSpan`・負のセルの位置・空の `Plots` と `Cells`・格子の外のセル・重なるセル・負の `Spacing` と NaN・257 個のプロット・パネルの数の和が 257 枚（ファセットのプロットを並べて）。`Render(PlotSpec)` と `Render(FigureSpec)` を切り替えると相手の計画を捨てる。並び（偽の `ITextBackend` で §4.6 の「図の配置」の式の値）: concat の行と列（3 個を 2 列で 2 行、`Columns` がプロットの数より多い、null で 1 行）、Wc と Hc と S と余りが右と下、またぎの幅と高さ、図のタイトルの帯と位置。セルの中: 各プロットの記録が、同じ大きさの描画先に 1 枚で描いた記録をセルの左上にずらしたものと同じ（直交座標、ファセット、polar、凡例とカラーバーつき）。背景: 描画先が図の背景、セルがプロットの背景、空のセルと S が図の背景。小さすぎる図で背景だけ、小さすぎるセルでそのセルの背景だけ。データ: 同じ列を読む 2 つのプロットでピラミッドが 1 つ、どのプロットも使わなくなった列のピラミッドを捨てる、全プロットの取り出しが 1 回。差分: プロット 1 つの domain の変化でほかのプロットの配置と記録の回数が変わらない、プロットを足すと新しい計画で、`Spacing` で全部を配置し直す、同じ値の新しいノードで何もしない、同じ `PlotSpec` を 2 か所に置いた図。確保: 温まった後、concat と grid の描き直しが確保しない（プロットの y の domain を交互に 2 つ、仕様はフレームごとに新しいノード）。ミュータント: セルの式（⌊⌋ と S）、またぎ、concat の欠けた行、重なりの検査、ピラミッドの共有で、それぞれ 1 つ以上のテストが落ちる。描く（WARP）: 場面 (38)・(39) |
| ラベルの確保（I1c） | span の `DrawText`（Core）: 文字列の `DrawText` と同じ記録・検査（空の span は何も描かない）、置き場が伸びる境（文字の和が初めの大きさを超える）、`Clear` の後に同じ記録。文字で引く整形のキャッシュ: 同じ文字の span と文字列が同じ項目に当たる（`Shape` の呼ばれた数で見る）、8,192 を超えて最も古いものが追い出され、その置き場が次の項目に使われる。`ITextBackend.Shape` の新しい形を偽のバックエンドと DirectWrite で（グリフと行が前の形と同じ。使い回す `ShapedText` に最後のテキストだけが残る）。DirectWrite で空の文字列がグリフなし・幅 0 の 1 行・1 行分の高さ（§5.6 の寸法の契約。空の span でも null でないポインタを渡す、PR #271 のレビュー）。ラベルの置き場: 既定の数と日時の書式と利用者の書式が前の文字列と同じ文字を書く（行 G3 のテストの文字列と比べる）、置き場が伸びる境（軸のラベルの文字の和が初めの大きさを超える）、利用者の書式の契約（偽と範囲の外の `InvalidOperationException`）が前と同じ。確保: 温まった後、x の domain を毎フレームずらして新しいラベルが出続ける 300 フレーム（数の軸と日時の軸、偽の文字のバックエンド）で 0 B。Windows では DirectWrite でも 0 B。利用者の書式の場面でも 0 B |
| 対話の土台（I1a） | 入力（Core、偽のバックエンドと偽の文字のバックエンド、偽の `TimeProvider`。§6.6 の約束のとおり Linux でも動く）: 4 つのイベントの値、ほかのスレッドからの呼び出しの `InvalidOperationException`、使わなかった入力で偽。場所（`HitArea`）: パネル・4 本の軸の帯・凡例・タイトル・外の各々の 1 点と境（端の画素）、flip。ビューの操作の API: `ZoomAt` の中心の値がズームの前後で同じ画素にある（原点と差の組、1e12 を超える原点で）、`Pan` の量、`ZoomToRect`、`SetView`、`Reset`、軸の指定、`ViewRange` の 4 つの口（time の軸で 2026 年の ns の `long` の範囲を `FromValues(long, long)` で置き、`Origin`・`Lower`・`Upper` で読んで渡し直すと同じ値、`double` の口では 1 ns が落ちること）、原点の付け直しの後の下端の差が [0, 1)。制約: 直す・止める（止めたら通知もフレームもない）、ズームの限界の下限で境界が狭義に増加する、`AutoRangeY` が見える区間のピラミッドの min / max（総当たりと比べる）と、前の Y を残す場合（x が log、Stat の線だけ、区間に並ぶカテゴリで分けた線）。（「全体表示から動かないプロット」の項は、行 I1b でファセットと band の軸と polar を動かしたので外した。その振る舞いのテストは I1b の行）。通知: 理由ごとの `ViewChanged` が 1 回、アニメーションでは行き先で 1 回、仕様の写像が変わると `Spec` で全体表示。履歴: ドラッグ 1 回・矩形ズーム・全体表示・300 ms のホイールのまとまり（299 ms と 300 ms の境）が各 1 項目、深さ 100 の境、戻った後の操作で進む側が消える。アニメーション: 150 ms の補間の途中の `CurrentView`（3 次の減速の式と比べる）、終わりで行き先と同じ、途中の次の操作が行き先から続く、0 でなし、続く間フレームを要求する。フレームの要求: 何度変わっても `RenderFrame` までに 1 回。ツールの枠: 割り当ての表の順、`Capture` の間は外へ出ても同じツール、`Release`、`Escape` とポインタの `Cancel` で `Cancel`、`DragThreshold` の境（クリックとドラッグ）、ダブルクリックの時間と距離の境、表を空にするとどの入力も偽。既定の表の各行を、入力の台本で 1 つずつ（ビューと履歴で確かめる）。自前のツールを足して、組み込みの前に呼ばれる・`Overlay` が記録の最後に乗る。入力の台本: データの座標の位置が今のビューで画素に直る、`Wait` が時刻を進める。記録と再生: 4 種類のイベントを書いて読み戻すと同じ列、記録した操作の再生で同じビューと同じイベントの順、大きさの違う描画先で `InvalidOperationException`。ビューの段（§4.8）: ビューだけの変化で学習とデータの段が走らない（数で見る）、ビューの軸は nice を当てない。確保: 温まった後、ホイールのズームとパンの台本の各フレームで 0 B（行 I1c の後、偽の文字のバックエンド）。描く（WARP）: 矩形ズームの枠の場面のゴールデン画像 1 つ（§10.1）。範囲の幅（§4.8、Issue #403）: `SetView` と制約の `Set2D` が、幅が `double` に収まらない範囲（x と y のそれぞれ）で `ArgumentException`。幅が有限な範囲 [−8e307, 8e307] の y で、2 倍の縮小（上端が ∞ になる）、幅を ∞ にするパン、矩形ズーム、アニメーションの途中、二次のスケールの追従が、ビューを変えず `ViewChanged` を出さない。`AutoRangeY` が、見つけた Y の幅が有限でないとき前の Y を残す。nice が広げると幅が有限でなくなる学んだ domain（広げる前の幅が `double.MaxValue` に近い範囲。テストが広げた端を確かめる）で、広げずに学んだ domain で描く。幅が 0.4 · `double.MaxValue` のビューで、ビュー 3 つ分のパンが動き、パネルの上端から 2 つ分上の画素の値が読める。`double.MaxValue` より離れた 2 つの範囲と、原点を `long` の両端に収めた 2 つの範囲の間のアニメーションが、途中で 3 次の減速の値をとり、行き先で終わる |
| 図・ファセット・二次（I1b） | 二次のスケール: パネルの中のホイールとパンで主と二次が同じ割合で動く（それぞれの範囲の中の割合が前後で同じ）、制約が主に加えた変化を二次が同じ割合で受ける、二次の軸の上の操作が二次だけ、変換の軸が主に従う。反転したスケール: ズームの中心の値がズームの前後で同じ画素にあり、パンでデータがポインタに付く。ファセット: `Fixed`・`FreeX`・`FreeY`・`Free` の各々で、あるパネルの操作で共有の軸を持つパネルがすべて同じビューになり、自由な軸はそのパネルだけ。通知はビューが変わったパネルごとに 1 回（共有の軸があれば 2 つのパネル、`Free` では 1 つ）。キーボードが最後に操作したパネルに向く。履歴の 1 項目が全パネルを戻す。`AutoRangeY` がファセットのパネルで y を残す。場所: 自由な y の左の帯がそのパネルの `AxisY`、2 行 2 列の `Fixed` で下の行のパネルの下が `AxisX` で上の行のパネルの下（行の間）が `Figure`、右の列のパネルの左が `Figure`、上の見出しの帯が `Figure` でその外が `AxisX2`。図: 押したときのプロットがドラッグの間の相手（ほかのセルへ出ても）、ホイールがカーソルの下、キーボードと戻るが最後に操作したパネル、各プロットのビューと履歴が独立、`PanelId` のプロットの番号（パネル、タイトル、凡例）。`ResetAll` がすべてのプロットを全体表示に戻す。`SetFigure` で、同じプロットならビューが残り、写像が変わったプロットだけが全体表示、プロットの数が変わればすべて全体表示。band の軸: 番号の空間のビュー、範囲の外のカテゴリを描かない、ラベルの間引きが見える範囲に当たる、パンしてもラベルが k の倍数の番号のカテゴリに留まり、両方に出るラベルはパンの画素だけ動く。polar: 半径だけが動き、θ は全周（違う θ の `SetView` で `ArgumentException`）。上へのパンで y が幅の 30 / (R − r0) だけ下がる（データが外へ動く）、矩形ズームで y が中心から最も近い点と最も遠い点の割合の範囲になる、外側の縁の外の線を描かない（§4.4。`CoordPolarTests` の外側の縁の 2 件も）。確保: ファセットのホイールと図のドラッグで、温まった後 0 B |
| WPF のホスト（W1a） | 変換（純粋な関数、`InputTranslator`・`TouchTracker`）: マウス・ペンのボタンと押されているボタンの組、修飾キー、`PointerKind`、位置が DIP から画素へ倍率 1・1.5・1.25 と 2 で、DIP の大きさから画素への丸め、`Delta / 120`（端数を含む）、`WM_MOUSEHWHEEL` の値（高い語の delta、符号つきの画面の位置）、キーの表（両方の列とテンキー、知らないキーは None）、1 本指がポインタで 2 本目が 1 本目の `Cancel`、指がすべて離れるまでジェスチャ。ビュー（`tests/HyperPlot.Wpf.Tests`、`Dispatcher` の専用のスレッド、値を受ける口から）: 押したらフォーカスとキャプチャ、ドラッグのパンがビューの外でも同じツールに届く、離すとキャプチャを放す、キャプチャの喪失で `Cancel`（その後の移動でパンしない）、ホイールとキー（Add）がズームし知らないキー（F1）は使わない、`WM_MOUSEHWHEEL` がビューの上でだけ 1 目盛りで届く（テストのツールで受ける）、1 本指のドラッグ・2 本目の指・Manipulation の `Pinch` と `Scroll`・1 本指の Manipulation は何もしない、`Focusable` と Tab で止まる。破棄（Issue #601）: 窓に残した破棄済みのビューに、マウスの 4 つのイベント、ホイール、`WM_MOUSEHWHEEL`、タッチの 3 つのイベント、Manipulation の 3 つのイベント、キーの 2 つのイベント、ビューの大きさの変化、`Spec` の変更を送っても投げず、イベントを使ったことにしない。ドラッグの途中の破棄でマウスと指のキャプチャを放し、そのときのキャプチャの喪失で投げない。マウスが乗ったビュー（WPF 自身の状態。窓がキャプチャを持つ間の `WM_MOUSEMOVE` で作る）を木から外して破棄し、`Dispatcher` を回すと、破棄の後に届く `MouseLeave` で投げない。大きさと DPI: エンジンの大きさと倍率がビューの DIP と今の DPI から、ウィンドウの大きさを変えると追う、たたんだビューは描かず欲しいフレームがあっても tick から外れ、同じ大きさで戻すとつないで描く。`Resize` がデバイスの喪失で投げても配置に出さず、次のフレームで作り直して新しい大きさで描く。`Resize`（Core）: 同じ値で何もしない（描画先もフレームの要求も）、大きさで描画先を作り直し、ビュー・履歴・ピラミッドが残る、倍率だけなら描画先が残り配置が新しいエンジンと同じ、M4 の場所を超えて広げると新しいエンジンと同じ記録、アニメーションが続く、図のセルを置き直す、範囲の外で `ArgumentOutOfRangeException`。`Spec`: `FigureSpec` と `PlotSpec` を描き、ほかの `SpecNode` で `ArgumentException`、null で画像を外し、要求の残ったフレームがあっても tick から外れ、また置けば描く。フレームの時機: フレームが続く間つないだまま、写しが表示されて何もしない呼び出しで外す、`Unloaded` の間は要求があってもつながず `Loaded` でつなぐ。WPF の実際の tick で描く（`OsTiming`）。写し（`tests/HyperPlot.Rendering.D3D11.Tests`、D3D9Ex のアダプタ 0 のバックエンド）: 写す前の受け取りが偽、`Present` の後に受け取りがいずれ真で、その共有ハンドルを D3D9Ex で開いた画素が描画先と同じ、渡した方に写さない（渡した方が新しくても古くても）、別のバックエンドか違う大きさか null の `source` で例外、アダプタの LUID（指定のアダプタ、ないアダプタで WARP）。読み出し（WARP）: 写す前は偽、`TryRead` の画素が描画先と同じで stride の残りに書かない、読んだ写しを 2 度読まない、2 回写すと最後の写しを読むまで `HasUnread` が真で、読み終えた画素が最後の描画先と同じ、stride と大きさの検査。デバイスの喪失で写しと読み出しが作り直される。D3DImage の道（D3D9Ex、CI の Basic Render Driver でも走る）: 描いたフレームが `D3DImage` に渡り、その画素がエンジンの描画先と同じ。読み出しの経路: フロントバッファの喪失で読み出しへ移って `WriteableBitmap`（`Pbgra32`）の画素が描画先と同じ、戻ると共有へ戻る。WPF 自身の通知でも同じ（`OsTiming`、Issue #556）: プロセスの描画モード（`RenderOptions.ProcessRenderMode`）をソフトウェアにすると `D3DImage` がフロントバッファの喪失を知らせ、読み出しへ移って画素が描画先と同じ、既定に戻すと 10 秒以内に真に戻り、共有テクスチャの画素が描画先と同じ（ソフトウェアの描画で喪失の通知が来ない機械では飛ばす）。アダプタが合わないとき（WARP のバックエンドを渡す）は読み出しで描き、渡したバックエンドはビューの後も使える。デバイスの喪失（バックエンドの偽の喪失）の後に作り直して描く。D3D9Ex のデバイスの喪失は `CheckDeviceState` の結果を差し替える口で起こし、作り直して描く。作り直しを失敗させる口で、作れない間は読み出しで描き、作れたら共有へ戻る。写しを待つ間にフロントバッファの値が変わっても投げず、次のフレームを読み出しで描く。バックエンド: 同じ `Dispatcher` の 2 つの `HyperPlotView` が 1 つを共有し、`Dispatcher` の終わりで解放、渡したバックエンドは解放しない。重ね: プロットの上に置いた WPF のボタンが、その場所でポインタを取り、ほかの場所はビューが取る（要件 H-2）。確保: HyperPlot の 1 フレーム（エンジンの描画と写しと受け取り、読み出し）が温まった後 0 B（WARP、WPF のないスレッド。WPF の API の分は §7.2 の例外） |
| 暫定の表示（W1b1） | Core の待たないエンジン（`TestStorage` でワーカーを止める。止めたチャンクは、テストの終わりの前に放す。ピラミッドの解放は作っている最中のチャンクを待つので、放さないと監視の 30 秒まで止まる）で: 構築中のピラミッドで `RenderFrame` が待たずに描き、その層の最後の抽出が暫定、y のビューが統計のあるチャンクの範囲の中、`IsProvisional` が真、`ProvisionalChanged` が 1 回、フレームの終わりに次を要求する。ピラミッドができると `ProvisionalChanged` が 2 回目、全体表示の y が列全体に広がり、利用者が置いたビューは動かず、その後のフレームは要求しない。統計のない `Column<T>` の X の層は、できるまで描かず（記録した層の数）、その系列は抽出から外れ（点 0）、できると描く。縦の rule は、カテゴリの数（ワーカーを別の列で先に止め、数え上げを後ろに待たせる）と、数の x の単調性の確認に要る統計（X を止める）ができるまで描かず、できると描く。カテゴリの bar・errorbar・積み上げの bar は、最初の構築の間は描かず、できると描き、`Invalidate` の後の作り直しの間は前の版を同じ数だけ描き、y のビューが前のまま（前の統計で代える）、フレームは暫定。失敗: ピラミッドの `Fault`、X の統計、カテゴリの最小と最大、積み上げの和の例外、単調でない X（線と縦の rule、データの誤り）の各々で、`RenderFrame` が投げず、`WorkFailed` が 1 回（プロット 0 と層 1、その種類の例外）、その後のフレームで 2 回目を出さず、ほかの層は描かれ、失敗した層だけが残ったフレームは暫定でない。列を直して `Invalidate` すると、作り直して描く（記録した層が 2）。版が変わらなくても、ほかの理由（描画先が M4 の出力の場所を超えて広がる）で層を作り直すと、X の統計の失敗をもう一度試して描き、2 回目の `WorkFailed` を出さない。図の 2 番目のプロットの失敗はプロット 1。`HeadlessRenderer` は今までどおり待って、失敗を包まずに投げる（既存のテスト）。確保: 暫定の間のフレーム（学び直し、配置、抽出、記録をやり直す。ビューは動かさない。新しい目盛りのラベルの整形は、キャッシュの最初の項目で確保するため、行 I1c）が温まった後 0 B。WPF: 共有テクスチャの写しの `HasUnread` が、2 回写すと最後の写しを受け取るまで真で、受け取った画素が最後の描画先と同じ（D3D11 のテスト） |
| 層を作る段（W1b2） | Core の待たないエンジン（`TestStorage` でワーカーを止める）で、Stat の各種類（ビン・密度・平滑・2D のビン・数え上げ・要約と分位）、数の x の積み上げ、分けた系列の集め、ファセットのそれぞれについて: 最初の構築の間、`RenderFrame` が待たずに戻り（呼んだスレッドが列を読まない。`TestStorage` の `Watched` に呼んだスレッドを置き、その読みの数が 0 であることを見る）、その層を描かず、フレームが暫定。放すと、作り終えた次のフレームから描き、待つエンジンの同じ仕様と同じ要素を描く。列の `Invalidate` の後は、新しい層ができるまで古い層を同じ数だけ描き、ほかの層を作り直さない（ほかの層の計画が同じものであることで見る）。集め直しの間は暫定。ファセットのパネルが分からない間は背景とタイトルだけ（記録した層が 0）。データの段の変更では新しい層ができるまで描かない。作る段の失敗（ワーカーの例外、ビンの上限、単調でない積み上げの x、パネルの上限）で `RenderFrame` が投げず、`WorkFailed` が 1 回、版が変わると作り直す（パネルの上限は、ファセットの列を変えられないので、層の列の版で作り直してもう一度失敗することを見る）。作っている途中でエンジンを捨てても待たず（`Dispose` がすぐ戻る）、作った列が放される（仕事が終わった後、保管庫のピラミッドが 0）。ヘッドレスは今どおり待つ。確保: 作り終えた後の暫定のフレームが温まった後 0 B。保管庫ごとにタスクが 1 つ（Issue #297 の決定 10）は、作りで守り、テストしない（止まるスレッドの数は外から確かめにくい） |
| ラスタのミップマップ（W1b3） | Core の待たないエンジン（`TestStorage` でワーカーを止めた数のラスタ）で: 最初の更新の間、`RenderFrame` が待たずに戻り（呼んだスレッドが列を読まない、`Watched`）、その層を描かず（記録した層が 0）、フレームが暫定。放すと、待つエンジンと同じタイルを記録する。列の `Invalidate` の後の更新の間は、前に置いたタイルの記録の数が同じで、そのフレームに頼むタイルが 0（段 0 も）、フレームが暫定。更新が終わると、変わった行のタイルを送り直す。平均の失敗（止めたチャンクの読みの失敗）で `RenderFrame` が投げず、`WorkFailed` が 1 回、同じ版では作り直さず（失敗の後のフレームで平均の仕事が増えない）、版が動くと作り直して描く。失敗したチャンクの行は、次の更新で作り直す（今の不具合。直す前のコードで落ちることを確かめる）。更新の途中でエンジンを捨てても待たず（`Dispose` がすぐ戻る）、平均の仕事が終わった後に段のメモリが解放される。ヘッドレスは今どおり待つ。確保: 更新の間の暫定のフレームが温まった後 0 B。つなげた Task で進め、待つスレッドを作らず `MakingQueue` に積まないこと（Issue #314 の決定 1）は、作りで守り、テストしない（止まるスレッドがないことは外から確かめにくい） |
| ヒットテスト（I2a） | `HitTest`（Core、エンジン）: `X` で系列ごとにカーソルの x に最も近い行（総当たりの基準と一致、等間隔と保存された X、NaN の欠けを飛ばす）、`XY` で半径の中の最も近い点（総当たりの基準の最も近いものから半画素の内。20 万点で全体表示とズーム。各点を画面に写す総当たりの基準の時間のため、半径の外では答えない）。rule・segment・text・custom は答えない。分けた系列とファセットは元の行、Stat は派生の行と印。二次のスケールの層の x と y がその層の単位。パネルの外で 0 件、図ではカーソルの下のプロット。バッファが足りないとき入るだけ書き、戻り値が合計。ピラミッドを `TestStorage` で止めた間は待たずに答え、暫定の印（1 本のプール、`testing.mdc`）。X の統計を止めて描いていない層は答えない。`X` は半径の外の行も返す（半径を 1 画素にしても、カーソルの x に最も近い行）。image はテクセルの中心と要素の番号（ファセットの中の image も同じ番号）。図ではカーソルの下のプロットの表の行。polar のパネルで 0 件。数の x の積み上げの系列は、積み上げの表の行と派生の印。積み上げの系列の番号は群ごとに 2 つずつ（正の側 2 · 群、負の側 2 · 群 + 1）で、群をまたいでも側をまたいでもぶつからない。area の各側は外側の縁だけで答え、見つけた行で高さのない側は答えない。統計も同じ番号で、片方の符号の積み上げも群ごとに 1 つ（正なら 2 · 群、負なら 2 · 群 + 1）で答え、Stat の積み上げも同じ。点の選択は両側の点を落とさない（`HoverTests` の積み上げの印の色、PR #352。`ElementHitTests` と `SelectionTests` の積み上げの area、Issue #361）。描く前は `InvalidOperationException`。確保: 温まった後の `HitTest` が 0 B |
| ホバー（I2b） | `HoverTool`（Core、偽のバックエンド、`HoverTests`）: 既定の割り当てにあり（移動・なし・パネル、既定の設定）、ポインタの移動で `Hover` が `HitTest` と同じヒットになり `HoverChanged` が 1 回、同じ行の上の移動（`Distance` だけ違う）では出ない。パネルの外とポインタの外出（`Leave`）で空、そのとき 1 回知らせてフレームを要求。修飾キーの合わない移動とボタンを押したままの移動で空。`HitMode.XY` と半径（DIP。倍率 2 の描画先では 2 倍の画素）、範囲の外の設定の値で `ArgumentOutOfRangeException`。クロスヘアの向き（なし・縦・横・両方。flip でも画面の縦）、印、ツールチップの設定。割り当てから外すと次に描き直すフレームで空、移動も何もしない。移動に `Ignored` を返し、後ろの移動のツールも受ける。ほかのツールが掴んだら空。全部を描き直すフレーム（キーのパン、ホイールのズーム、暫定が解けたとき）で、最後の位置でヒットし直す。記録（`RenderList`）: 縦のクロスヘアがポインタの画素の列でパネルの高さいっぱい、印が各ヒットの点に系列の色（線の色、area の塗りの不透明の色、分けた層のカテゴリの色、積み上げの群の色）で背景の色の輪の上、ツールチップの行が既定の書式（`Label` か Geom の名前、軸の書式: time は目盛りの最も細かい区切り、log は有効数字 3 桁、利用者の書式、書けなければ `G6`）、背景の箱と前景の文字、`TooltipFormatter` の行と偽で描かない、書いた長さが範囲の外で `InvalidOperationException`、はみ出す向きは反対側。層の合成（Core）: マウスだけのフレームで計画が記録し直さない（記録の数、写し 1 回、描く並び 1 つ）。ビュー・列の版・大きさ・仕様（テーマ）・デバイスの番号で描き直し、暫定のフレームは残さない。描くものがないマウスだけのフレームは写すだけ。D3D11（WARP）: `Copy` が全画素を写し、大きさ違い・同じ描画先・別のバックエンド・null を拒む。`DeviceGeneration` が喪失の後の作り直しで 1 増え、ほかでは動かない。マウスだけのフレームの画素が、同じホバーを全部描き直したフレームと同じで、ホバーを外したフレームがホバーの前の画素と同じ。WPF: ポインタがビューの外へ出る（`MouseLeave`）と `Leave` が渡り、ホバーが空。確保: 温まった後のマウスだけのフレームが 0 B（同じ位置を回る。新しいツールチップの文字は整形のキャッシュの最初の項目を作る、行 I1c） |
| ヒットテスト（I2c） | 要素の層（Core、`ElementHitTests`、`HitTest` と各要素を画面に写した総当たりの基準）: 数の x の棒の `X` が x の最も近い行（隙間でも答える、NaN を飛ばす、4W を超えても同じ）、`XY` が棒の矩形への距離で半径の中の最も近い棒（行の多い窓は最も伸びた棒、根元の上と下）。カテゴリの棒が、カーソルの下か最も近いカテゴリの、根元の上なら最大の行と値、下なら最小の行と値（極値の行がワーカーの結果にある、同じ値は最初の行）。band が 1 画素未満（1e5 カテゴリ）では、画素列の区間で根元の上なら最大を持つカテゴリ、下なら最小を持つカテゴリの極値の行。積み上げの棒が、数の x は積み上げの表の行と外側の端、カテゴリの x はセルの行で、派生の印と群ごとに 2 つの番号、fill は割った後の値。並べた棒が元の表の行とデータの x で、印は並べた棒の中心。エラーバーが 1 行で 2 系列（下と上）、`XY` はカップを含む距離（4W を超える窓は極値で選ぶ: 上、下、間の 3 つの場合）、カテゴリの x は極値の行。矩形が `X` で x の幅と y の範囲（なければ y の最も近いもの）、`XY` で広げた矩形、同じ距離は後の行、中心の x と y。flip と polar（0 件）。ホバーのツールチップがカテゴリの軸の値をカテゴリ名で書く。印の色が棒と矩形の塗り、エラーバーの線。数の x の積み上げの正と負の混じった群が 2 · 群と 2 · 群 + 1 の別の番号で、高さのない側は答えない。1 画素未満の band の `XY`。確保 0 B |
| 選択（I3a） | `SelectionTool`（Core、偽のバックエンド）: 既定の割り当てにある（Shift と左ドラッグはパネルで矩形・x 軸で X の範囲、Shift と Alt と左ドラッグで投げ縄、Shift とクリックで点、`Escape` は取り消す道具がなければ選択を消す）。`Selection` と `Selection2D` の値（種類、パネル、`X`・`Y`、投げ縄の割合の頂点、点）、`Select` の検査（パネル、polar、種類と中身の組、有限、頂点の数）と例外、`SelectionChanged` の回数（置き換え、点を足す、消す、仕様の写像の変化で 1 回）、ズームとパンで残る、`Select` と `ClearSelection`、polar のパネルは選ばない。投げ縄の頂点の間引き（1 DIP、1,024 点）と偶奇の内外。`SelectedRowsAsync`: X の範囲の系列は区間（総当たりの基準と同じ行、ビット列を作らない）、矩形と投げ縄はワーカーのビット列（総当たりと同じ行、呼んだスレッドで待たない）、点は行の並び、棒・エラーバー・矩形・image の答え方、カテゴリの x の棒とエラーバーは band の中央で行を選び、カテゴリの積み上げは矩形と交わる片のセル（派生）、分けた層とファセットの元の行、Stat と積み上げの派生の印、rule・segment・text の空。強調（`RenderList`）: 範囲の矩形（投げ縄は多角形）が `Foreground` の 15 %、線の層の範囲の部分が 2 倍の太さ、選択を変えたフレームが計画を記録し直さない。確保: 強調したマウスだけのフレームが温まった後 0 B。`Select` の範囲の幅（Issue #403）: 矩形・X の範囲・投げ縄の x と y のそれぞれで、幅が `double` に収まらない範囲が `ArgumentException` |
| 注記と注釈（I4a） | 仕様（Core）: §4.8 の「検査（行 I4a）」の各例外（null の並びと要素、1,025 個、有限でない値、負の `Panel`、正で有限でない太さ・大きさ・半径、null の文字列、名前のない列挙、二次のないスケールの `Data2`、polar の `Data` の矩形、polar の半分ずつの点）と、`Annotation` の 4 つの口と `PlotBuilder.Subtitle`・`Caption`・`Annotate`。配置: 副題と注記が帯を取り、パネルがその分だけ縮む、副題はタイトルの下・注記は右下（図のセルの中も）。描き方（`RenderList`）: 4 種の命令（線の折れ線、矩形の縁と塗り、テキストの文字列と揃え、マーカーの 3 つの形。行 R3f から、マーカーは `DrawMarkers` の記録で、6 つの形は R3f の行で確かめる）、既定の色・太さ・大きさ、軸ごとの固定（`Data`・`Data2`・`Panel`、ズームで `Data` は動き `Panel` は動かない）、flip（`Panel` も軸の向きに沿い、x が画面の縦。`X` が `Data`・`Y` が `Panel` の点が決まる）、注釈の上の場所が `Panel` の項目にも合う（ホバーとホイールが注釈の上でも効く）、polar（点と真っすぐの線、`Panel` の矩形）、パネルで切り抜く、ファセットの `Panel`（null はすべて、番号はそこだけ、外の番号は描かない）、注釈の変化は記録だけ（配置もスケールも変えない）、注釈は domain を広げない。ヒットテスト: 4 種の当たりと外れ（4 DIP の内と外）、ドラッグできない注釈は当たらない、重なりは後ろの注釈。`AnnotationTool`: 既定の割り当て（パンより前）、`Data` と `Panel` の軸の動き方（flip と polar を含む）、`Escape` で戻る、`AnnotationChanged` は離したとき 1 回（途中と取り消しでは出ない）、`Annotation(plot, index)` の値と例外、同じオブジェクトの注釈は動かした値を残し、新しいオブジェクトは仕様の値に戻る。確保: 注釈のあるプロットの温まったマウスだけのフレームとドラッグのフレームが 0 B。範囲の幅（§4.8）: 動かした量が `double` を超える注釈のドラッグで注釈が動かず、収まるドラッグでは動く |
| 計測（I4b） | 統計（Core、`Statistics`）: 総当たりの基準と一致（件数・平均は相対 1e-12、最小・最大は値が同じ）。チャンクの境と水準 3 のバケットの境をまたぐ範囲、両端が同じバケットの中、NaN の行、1 行と 0 行の範囲（0 行は NaN）、等間隔と保存された x、分けた層（カテゴリごと）、ファセット（測ったパネルの行だけ）、band の 2 本、area の値の線、棒や rule は出ない、span が短いとき書けた分。暫定: ピラミッドができる前は `Provisional`、できた後のフレームで求め直して知らせる。ピラミッド: 水準 3 のバケットの和が元の値の和と一致（NaN を除く）。Δ: 線形・log（データの差）・時間の軸の `DeltaX`・`DeltaY`・`Slope`、Δx が 0 で NaN。`MeasureTool`: 2 つの形のドラッグ（間も書き換える）、polar で測らない、既定の割り当てにない。残り方: ズームで残る、`Escape` の 3 つめの項目（選択があれば選択が先）、写像の変化で消える、新しく測ると置き換える。`Measure` の検査と例外、`ClearMeasurement`、`MeasurementChanged` の回数。表示（`RenderList`）: 線と印、範囲の塗り、箱の行、100 万件以上の件数が整数のまま、入りきらない「… (n more)」、`Format` の中身と偽、長さの外で `InvalidOperationException`。確保: `Statistics` の問い合わせと、範囲の計測を置いた温まったマウスだけのフレームとズームのフレームが 0 B（データの版が変わって統計が変わるフレームは、新しい `Measurement2D` の分を確保してよい）。Stat の層と積み上げた系列は派生の表の y で出る。範囲の幅（§4.8）: `Measure` と `Statistics` が、幅が `double` を超える範囲と、差が `double` を超える 2 点で `ArgumentException`。計測のツールは、値が `double` を超える画素で前の計測を残す |
| リンク（I3b） | `LinkGroup`（Core、偽のバックエンド）: 検査と例外（`None`・名前のないビット・負の番号、ほかのエンジンのグループ、ほかのスレッドからの呼び出し）、`Add`・`Remove` の真と偽、`AddPlot` がファセットの数の変化を追う。ビュー: `ViewX`・`ViewY`・`View` のそれぞれで写る軸と写らない軸（二次のスケールは主と同じ割合）、原点と差の組のまま写る、種類の違う軸・polar・band の並びが違うメンバーを飛ばす、制約を起点に返さない、メンバーの履歴に積まず戻る・進むも広がる、アニメーションの行き先が同じ、`ResetAll` は写さない。知らせ: 起点が先でメンバーは（プロット、パネル）の順に 1 回ずつ（理由 `Link`）、ファセットの共有する軸とリンクの閉包で各パネル 1 回、ハンドラーの中の `SetView`・`Select` は今の広げの後、推移閉包。消えたパネルを飛ばし、また描かれたら次の変化から効く（描かれ直したときには写さない）。カーソル: クロスヘアと印をメンバーにも描き（`RenderList`）、ツールチップは起点だけ、`Hover` は起点のヒットだけ、ツールの `Mode` が `XY` でもメンバーのヒットは `X`、種類の違う軸と並びの違う band の軸の線と印を描かない（x が違えば縦の線と印、y が違えば横の線）、二次の軸だけの変化は写さない。選択: 別のプロットへの写し（X の範囲の `Y` はメンバーの y 全体）と `SelectionChanged`、同じプロットのファセットのパネルへの当て方（強調と `SelectedRowsAsync` の行）、`Points` を写さない、種類の違う軸と並びの違う band の軸のメンバーを飛ばす、消すのも広がる、写像の変化で消えた起点の選択はメンバーに写さない、グループを外しても同じプロットのパネルへの当て方は次の選択まで残る、コードの `Select` も広がる。確保: リンクしたマウスだけのフレームとズームのフレームが、温まった後に 0 B |
| アクセシビリティ（W1c） | `Describe`（Core）: 1 枚の図・ファセット・図の各々で、プロットの種類、タイトル、各軸のタイトルと今のビューの範囲（軸の書式、time の軸の日時）、系列のラベルと Geom、ファセットのパネルの数。カテゴリの軸の最初と最後の見えるカテゴリ名と数、polar の角と半径、flip でも x と y の名前。失敗した層と作っている途中の層に「not drawn」、全部の層を作っている間は軸を書かず全部「not drawn」。二次の軸も書く。暫定のフレームの後に「(provisional)」。ビューを動かすと範囲が変わる。描く前は `InvalidOperationException`。要約を作った後のフレームが温まった後 0 B（Issue #323 の決定 5。計測は置かない）。`HyperPlotView` の `AutomationPeer`: 種類が `Image`、`Name` が `Describe` の文、`AutomationProperties.Name` を置くとそちら、聞き手がいるときだけ知らせる。仕様の変化はそれを描いた最初のフレームの後、null の仕様は空の `Name` ですぐ、ビューの変化は偽の時刻で最後の変化から 500 ms の後に 1 回だけ（その間のフレームでは知らせない）、暫定でなくなったときにもう一度 |
| ガイドと配置（G3） | 目盛り（Core、偽の `ITextBackend` で測る）: 拡張アルゴリズムの探し方が、枝刈りなしの総当たり（j ≤ 8、k ≤ 30、z は §5 の最初から 6 つ上まで、start は §5 の範囲）と同じ候補を選ぶ（乱数の範囲・軸の長さ・目標の間隔で 100 通り）。点数の 4 項が §4.6 の式の値で、重みが 0.25・0.2・0.5・0.05（疑似コードの入れ替えた重みと違う候補になる範囲を 1 つ含める）、v が 0 を含む目盛りで 1。`Nice` が偽で目盛りがすべて domain の中にあり「埋める」条件を満たし、真で domain を覆い、domain が [lmin, lmax] になる。軸が短くてすべて重なるとき目盛りを描かない。重なりの値の 3 つの場合（1.5 em ちょうど、その間、重なり）。値が M · 10^e で正確（0.1 刻みの 0.3 が "0.3"）。負の範囲・0 をまたぐ範囲・1e300 と 1e-300 の大きさ。pow と sqrt と利用者の `IScale` の目盛りの画素が `Forward` の位置。log: 1 桁に満たない範囲で linear の選び方、3 桁に満たない範囲で {1, 2, 5} · 10^k、多い桁で j 個おき、重ならない、目盛りが 2 つを下回る j で止まる、nice が 10 の冪に広げる、nice の候補の当たる条件を広げた domain の画素で測る（広げる前の画素では当たり、広げた後は重なる候補を選ばない。symlog と time も）、広げた domain で当たる候補がなければ nice なしの選び方になり domain は学習したまま（log の 0.3〜3,000 を 250 画素、間隔 90）。symlog: 0 を含み両側、10 · C に届かない domain で linear。time: 各段（ns から年まで）が選ばれる範囲、置き方（7 日が月曜、月の 3 と 6 が 1 月から、年が倍数、日の 2 が 0001 年からの日数）、ns の単位で 2262 年の近くまで正確、`Ticks` の単位で 100 ns の倍数でない刻みを使わず、ms の単位で ms より細かい刻みを使わない、起点より前（1969 年）が ⌊⌋ で分かれる、`boundary` が目盛りごとに最も粗い境、`DateTime` の範囲の外の domain が `InvalidOperationException`（`ShowAxes` と `ShowGrid` が偽なら投げない）、nice が刻みの目盛りに広げる。書式: 拡張アルゴリズムの軸で小数の桁がそろう、log で目盛りごと、12 文字を超えると軸のすべてが指数の形、負の 0 を書かない、time の 9 つの境の形。利用者の書式: 偽・64 を超える `charsWritten`・負の `charsWritten` が `InvalidOperationException`、投げた例外がそのまま出る、0 文字のラベル（`DrawText` を記録せず、重なりでは幅 0 として隣のラベルとの間を測る）。（行 G3 の「文字列の表」の項は、行 I1c で表を消したので外した。ラベルの文字の置き場のテストは I1c の行）。配置（偽の `ITextBackend` で、パネルの矩形が §4.6 の式の値）: タイトルあり・なし、凡例あり・なし、軸のタイトルあり・なし、倍率 1 と 1.5（丸め）、`ShowAxes` が偽、y を x より先に選ぶ（y のラベルの幅が W を決める）、小さい描画先で背景だけを描き例外を投げない。記録（`RenderList` の命令の列を見る）: §4.6 の描く順、パネルの切り抜き、太さ 1 と 2 の線の位置（奇数は ⌊p⌋ + 0.5、偶数は ⌊p + 0.5⌋）、太さ 1 と 2 の軸の線がパネルの画素に重ならない（WARP で、パネルの最後の行と最初の列が軸の色を持たず、そのすぐ外が持つ）、目盛りが軸の線の中心から始まり、丸い端を含めた外の端がパネルの辺から T、凡例の見本が `Style` の s 倍、文字のスタイルが `Foreground`・大きさ · s・`FontFamily`・`Locale`。テーマの検査（メンバーごとの範囲の外、s を掛けて 512 を超える大きさ、null のテーマ）。`HeadlessRenderer` の `scale` の 0・負・NaN・∞。倍率: 1.5 でデータの線の太さと破線の長さ（`On`・`Off`・`Offset`）が 1.5 倍で記録され、1 で行 G1 と同じ値で記録される。倍率 1.5 の `HeadlessRenderer` の `Render(RenderList)` の画素と `MeasureText` の値が、倍率 1 のものと同じ。`WithTitle` の null の scale と `PlotBuilder.Theme(null)` が `ArgumentNullException`。`PlotSpec.Title`・`Label`・スケールの `Title` が null のときと空のときのどちらも「なし」で、タイトルの帯・凡例の行・軸のタイトルの帯を取らない。差分（数え口）: 同じ仕様の描き直しは配置 0・M4 0・記録 0、タイトル・テーマ・ラベル・書式・軸のタイトルだけは配置 1・M4 0・記録 1、W を変えるテーマ（`Padding`）は M4 1、`Nice` は M4 1。矩形（WARP）: CPU の基準（§5.1 の ox · oy を背景の上に 8 ビットで合成したもの）と各チャネル 1 以内で一致する（整数の端、端数の端、1 画素より小さい矩形、半透明の 2 つの重なり）。幅か高さ 0 は何も描かない、切り抜き、§5.1 の引数の例外、温まった後の記録と描画が確保しない、喪失の後に同じ画素。確保: 温まった後、同じ仕様の描き直しが確保しない。2 つの domain を交互に描くと、両方を一度描いた後は確保しない。ゴールデン画像: §10.1 の場面 (6) と (7)。サンプル（`SpecPlot`）は NativeAOT で発行して警告 0、実行して 2 枚の PNG を書く。行 G1 と G2 の行の「手で組んだ記録との比較」と確保のテストは、§4.8 のガイドのないテーマで描く |
| 空間タイル索引（C3a） | `BuildSpatialIndex`（Core、自分のスレッドを持つ `PlotWorkerPool`）: 引数の例外（null の列、長さの違う列、`Rows` の `Start` が負か `End` より大きい、有限でない範囲と `Lower` が `Upper` より大きい範囲、破棄済みのプール）。総当たりとの一致（乱数のデータ: 一様、入れ子の塊、同じ位置に `LeafCapacity` を超える点、NaN と ±∞、x が有限で y が NaN の点、範囲の外の点、hi = lo の軸、列の一部の行の範囲。長さはチャンクと単位の境界をまたぐ）: 写しが有限な点をちょうど 1 回ずつ持ち、元の位置で元の列を読んだ値と合う。表のどのセルも写しの連続した範囲で、その点の符号がセルに入り、分けたセルの範囲が子の範囲をつないだものになる。葉の中の点が元の行の順に並ぶ。`PointCount` と `ExcludedCount`。有限でない値: 変換のある `float` の列で、`Forward` の結果が `float` に丸めると ±∞ になる点（k = 2 の pow の 1e30）が `ExcludedCount` に入り、範囲と写しに入らない。相手の軸が有限でない点の値（x が有限で y が NaN の点の x）が範囲に入る。点のない索引: n = 0（空の行の範囲と長さ 0 の列。メモリマップの列とネイティブメモリの列）で確保の口が呼ばれず、空 → 粗い → 確定の順に公開して状態が「完了」になり、`Fault` が null、`PointCount` と `ExcludedCount` が 0、範囲が両軸とも原点 0 で差が 0、表が根の 1 行、`Count` が `Inside` 0・`Touching` 0、`GetCells` が 0、長さ 0 の `ReadPoints` が例外を投げない。すべての値が NaN の列（n > 0）で `ExcludedCount` が n、ほかは同じ。`Count` は `Inside` ≤ 総当たりの数 ≤ `Inside + Touching` で、矩形がセルの境界に合うとき `Touching` が 0。`GetCells` は矩形にかかる葉をすべて符号の順に返し、`destination` が短いときも戻り値は条件に合うセルの数である。`ReadPoints` の x・y・行。量子化: 単調で、v = hi が 2^32 − 1、範囲の外が端の目。幅が `double` に収まらない範囲（`-double.MaxValue` から `double.MaxValue`）でも単調で、両端が 0 と 2^32 − 1。`RowsPerUnit` が 2^20 以下の 2 の冪。原点と差（不変条件 6）: 2026 年の .NET のティック（約 6.39e17）の `Column<long>` の x で、範囲の幅が 2^32 ティック以下のとき、1 ティックずつ違う点が別の格子の目に入り、`ReadPoints` の x が `Int128` で引いた差と一致する。範囲の原点が、整数の列で最小、`double` の列で ⌊最小⌋。変換のある `float` の列で、写しの値から作り直した符号が同じセルになる。写しの値の型（変換なしは列の型、変換ありは `float` の列が `float`、ほかが `double`）と、元の位置の幅（幅を決める関数を n = 2^32 と 2^32 + 1 で見る）。数え上げ: 一様なデータが 2 回の走査で終わる。k が 1 と 4 の端。水準ごとに入れ子になった塊のデータで、走査が 25 回以下。同じ目に重なった点のセルを分け続けず `CoincidentLeaf` にする。表の上限: `TableShare` を小さくした入れ子の塊で、行の数が `MaxTableRows` 以下、浅い水準から分かれ、残りが `CappedLeaf` になる。カウンタと作業用の領域の大きさが §3.4 の「メモリ」の表の上限以下（internal の数え口）。D = 3 の部品（量子化・符号・数え上げ・表・書き込み）が 3 次元の総当たりと一致する。ワーカー 1・3・8 本で表と写しがバイトまで同じ。`IScale.Forward` が複数のワーカーのスレッドから呼ばれても結果が同じ。置き場所: メモリマップの列で一時ファイル、ほかはネイティブメモリ。一時ファイル: 子プロセスが索引を作っている途中で止められた後、`TempFolder` にファイルが残らない（Windows と Linux の CI）。確保の失敗（存在しない `TempFolder`、確保の口を差し替えた空きの不足、OS の判定を差し替えた `PlatformNotSupportedException`）が `Fault` に入る。状態: §3.4 の許す遷移をすべてと、許さない遷移を 1 つ（2 つ目のワーカーが構築を始めない。構築中にも、空いた 8 本のワーカーが 1 つの構築を競うときにも）。公開: 空 → 粗い → 確定の順で、そのたびに `Version` が増える。空のスナップショットの `Count` が `Inside` 0・`Touching` n。粗いスナップショットは `CoarseDensity` と `Count` が水準 8 までの総当たりと合い、`GetCells` が 0、`ReadPoints` が `InvalidOperationException`。`IsProvisional` の 3 つの条件。問い合わせの引数の例外（NaN の端、最小が最大より大きい矩形、範囲の外の `maxLevel`、長さの違うスパン、`PointCount` を超える範囲）。作り直し: `Invalidate` の後の `Acquire` が構築を積み、古い確定のスナップショットが暫定で答え、粗いスナップショットを公開せず、`IsComplete` が偽から真になる。構築中の x か y の `Invalidate` では、最後まで走ってから続けて作り直す。走査の間に値が変わる列（テスト用のストレージ）で、範囲を切る・点を捨てる・空きを埋めるのそれぞれが起き、どの位置にも実際の点が入り、スナップショットが暫定になる。失敗: 利用者の `IScale` の例外とチャンクを読む例外で状態が「失敗」になり、`Fault` が最初の例外を持ち、`Completion` がその例外で終わり、今のスナップショットが残る。版が進むまで積み直さず、進めば積み直し、成功しても `Fault` が残る。参照の数: 借りたスナップショットが差し替えと `Dispose` の後も読め、最後の `Release` の後に解放され、もう参照を足せない（internal の数え口）。`Acquire` と差し替えを数百回競わせて、解放済みのスナップショットを読まない。`Dispose`: 構築中の破棄、2 度目、破棄の後の `Acquire`、終わっていない `Completion` と `WhenComplete()` が `ObjectDisposedException`、破棄の後に公開しない。写しを閉じる: 一時ファイルの写しの `Closed` は、最後の参照を返す前には終わっておらず、終わった後は `TempFolder` が空である（確定の後の解放と、確保の後の失敗）。破棄で止まる仕事: 書き込みの単位に入ったワーカーを変換の中で止めておき、索引の `Dispose` かプールの `Dispose` が構築を止めた後に進めると、その単位は写しに 1 行も書かず、ほかの書き込みの単位も確定の公開も走らない。`fallocate` のないファイルシステムの確保（OS の判定を差し替える。Linux）は、1 MB ごとに止まったかを確かめ、4 つに分かれる確保の 2 つ目の前で `Dispose` を呼ぶと、3 つ目を確保せずに終わり、`Fault` は null で、`TempFolder` は空である。完了の順: 確定の公開の仕事の `JobEnded` の時点で、状態は「完了」で、`Completion` と `WhenComplete()` の `Task` は終わっておらず、`Task` を待った後にはすべての仕事が記録されている。プールの破棄: `Fault` と `Task`（すでにある `Fault` は替えない）。`WhenComplete()`: 完了した索引で終わった `Task`、`Invalidate` の後に作り直して終わる、版の進まない失敗で `Fault` の例外、待つ間の失敗、同時の呼び出しが同じ `Task`。`Acquire`・`Count`・`GetCells`・`ReadPoints`・`Release` が 0 B。テストは `Completion` を上限つきの watchdog で待ってから片付ける |
| 散布の生の点（R3a） | ビルダと検査（Core）: `Point` の引数の検査（別の表、`default` の参照）、`Size`・`Opacity`・`Shape` の範囲、§5.5.2 の「上限と例外」の各例外（1e7 行を超える層、polar と 131,072 行を超える層、索引の道の 65 の部分の層（64 は通る。行 R3d3 で外す）、カテゴリの x、`Position`・`Stat`・`FillBy`）。`DrawMarkers`: 記録の中身（中心・直径・形・乗算済みの色）、有限でない中心を描かないこと、引数の例外、続く命令が 1 つの段にまとまること。道: 131,072 行の層は CPU の道で索引を作らず、131,073 行の層は、カテゴリで分けた点の少ない部分も含めて、どの部分も索引を作って `DrawMarkers` に記録しないこと（64 のカテゴリに分けた層で確かめる）。ファセットで行を集めたパネル（どのパネルも 131,072 行以下）も、索引の道で描くこと。`Clamp` の軸では、ビューの外のセルのページも描き、CPU の道と同じ画素になること（WARP の画像）。点の少ない部分のページを、その点の数だけの大きさで予算に数えること。索引の道: 索引ができるまで描かず暫定の印が立ち、できたら消えること。ヘッドレスが待つこと。常駐していないページがある間は暫定で、1 フレームに 5 ページまでしか送らないこと。カテゴリで分けた層も、全部の部分のページを送り終えるまで暫定であること。ページの点が、写しの順を歩幅 104,729 でたどった順に 1 度ずつ並ぶこと。画面にかかるページを丸ごと 1 回ずつ描くこと（拡大した表示でも）。この 2 つの項目は、行 R3b2 で、ブロックの並びと見えるブロックの項目に替える（R3b2 の行）。列の版が変わったら前のスナップショットを暫定で描くこと。装置が失われた後に送り直すこと。構築の失敗（確保を失敗させる割り当て）: エンジンは層の全部の部分を描かず `WorkFailed` を 1 回出し、暫定の印を立てず、列の版が進んだら作り直すこと。ヘッドレスの `Render` が `Fault` の例外を投げること。セルの表: セルが写しの全部を重ならずに覆い、点の数が 32,768 以下か葉であること。`ReadBlock`: 書いた目盛りをセルの角と広がりで戻した値が、`ReadPoints` の値とセルの広がりの 2^-32 まで合うこと（チャンクとページとセルの境界をまたぐ並び、最後のページ、セルの端の点）。索引の道の層は、どの拡大でも `DrawMarkers` に記録せず、`ReadPoints` を呼ばないこと。WARP のゴールデン画像: 3 つの形、不透明と半透明、flip、polar（CPU の道）、数の列の色、カテゴリの色。精度: 範囲の 1 万分の 1 の幅の塊に 100 万点と、範囲いっぱいの外れ値を持つデータで、塊を画面いっぱいに拡大した画面（見える点は 131,072 を超える）と、一様な点で x だけを 14 万倍と 1,000 万倍に拡大した画面の、常駐の点の画素が、同じ点を倍精度で写した画素と 0.5 画素より大きくずれないこと（シェーダと同じ計算を CPU で行う試験と、WARP の画像）。ヒットテスト（CPU の道）: X と XY のモード、同じ距離の点（行 R3c から、最も近い距離から 0.5 画素の中で行の小さい方）、半径の外、分けた層の系列の番号、polar が答えないこと（索引の道の層が答えないことの項目は、行 R3c で外し、行 R3c の行の答え方の項目に替えた）。凡例の見本。Zero-Alloc: 2 つの道 |
| 密度と切り替え（R3b1） | 仕様と検査（Core）: `Draw` と `DensityNorm` の名前のない値、`DensityThreshold` が 1 未満の `ArgumentOutOfRangeException`（ビルダと `with` の両方）。1e7 + 1 行の層が例外にならないこと。切り替え（Core、偽のバックエンド）: 上限（`Inside + Touching`）がしきい値を超える画面で密度、しきい値以下で生の点、0.8 倍の幅の中では前の描き方のままであること（しきい値ちょうどと 0.8 倍ちょうどを含む。行 R3b2 から、しきい値以下の画面の生の点は、予測時間が境目を下回る層に限る。R3b2 の行の「予測時間」の項目。この項目の試験は、予測時間が境目を下回る小さい印の層で残す）。`Points` と `Density` が数によらないこと。CPU の道の層が `Density` でも生の点であること。部分の上限の和で決まり、部分ごとに分かれないこと。水準の選び方: ビンの幅が 1 物理画素以上の最も深い水準を、x と y の浅い方で選ぶこと（拡大の段ごとに、ちょうど 1 画素の境を含む）。タイルのないセルが祖先のタイルを使い、祖先もない葉が 1 つの塗りになること。同じ密さの点が、選んだ水準のタイル、祖先のタイル、葉の塗りのどれで描かれても同じ色になること（広さの正規化。3 つの写し方で）。濃さの上端が描くタイルの最大で、部分に共通であること。記録（Core）: 密度の `ImageInstance` の中身（面、矩形、祖先の読み方、変換、色の表、上端、0 を透明にする印）。常駐（Core）: 密度タイルが予算とフレームの送りを分け合い、常駐するまで暫定であること。粗い密度: 写しが `Coarse` の間は `Draw` によらず粗い密度を暫定で描き、`Full` で替わること。`Points` の層が予算を超える画面で、入るページだけ描いて暫定であること（行 R3b2 の 6 本目、Issue #674 で、見える各ブロックの先頭を描く項目に替えた。R3b2 の行の「`Points` と予算」。試験 `DensityTests.PointsLayer_OverTheBudget_DrawsThePagesThatFitAndStaysProvisional` は、`PointShareTests.OverTheBudget_DrawsTheSameFirstShareOfEveryBlock` に替えた）。WARP（D3D11）: 画像のピクセルシェーダが、密度の 3 つの写し方と層の色・写像で、CPU で求めた色と 1/255 以内で合うこと（c = 0 は透明、写像のときも）。今の画像の試験とゴールデン画像は変わらないこと（印を足しても、画像では 0 を描く）。ゴールデン画像: 一様と塊の 1e7 点の密度の全体表示（log、層の色）、viridis の写像、3 カテゴリに分けた層の密度（行 R3d1 で合成の画像に替えた）、粗い密度。凡例: 密度の層の行が見本のままであること。Zero-Alloc: 密度の全体表示と拡大、切り替えをまたぐ台本（数える前にガベージコレクションを入れる）。構造の大きさ（Issue #711、§8.5）: 決まり 1（Core、偽のバックエンド）: 計画がスナップショットを取り込んだ後、ページの場所の表 6 本と手放した場所の並びの長さとページの辞書の容量が、キャッシュを使う計画が持つ（スナップショット、ブロック）の組ごとのページの数の和であること（ページの数の違う 2 つのスナップショットを 2 つの計画が持つ場面）。その数のページを求めて置くフレームと、全部を手放すフレームが確保しないこと。部分の数が変わってブロックが変わった計画が、前の組のページを全部手放し、新しい組のページを置いた後も、使っている場所の数が表の長さ（上限）を超えず、表が伸びないこと（前の組のページを置いたままブロックを変え、新しい組のページを全部求める場面）。スナップショットが入れ替わった計画も、前の組のページを手放すこと。D3D11（WARP）: 同じ場面で、バックエンドのページの配列が表と同じ長さになった後、上限の数のページを送るフレームが確保しないこと。常駐キャッシュ（Core）: 作った後、2 つの形式に 960 面ずつ置くフレームが確保しないこと。961 面目が、今のフレームで使っていない最も古い面を追い出し、確保しないこと。喪失の後に置き直すフレームも確保せず、プールの配列が縮まないこと。ヘッドレスの 1 回の描画で 1,008 面を置くとき、面の送りの並びが伸びないこと。点のページの送りの並び（Core）: 最初の求めの後、段 1/512 のページの 5,120 個の読みを 1 フレームで送る予定にするヘッドレスの描画が確保しないこと。文字のキャッシュ（Core）: `TextEngine` を作った直後の表の容量が 8,192 項目以上で、8,192 個の新しい文字列を整形する確保が 8,192 × 568 B = 4,653,056 B ちょうどで、8,193 個目からの新しい文字列が 0 B であること。予算の判定（Core）: 生の点の層を並べる最初の `Decide` が確保しないこと（48 B、§8.5）。決まり 2（Core、偽のバックエンド）: 密度の面が届く前のフレームと、届いた後に同じビューを描き直すフレームで、画像の記録の数が同じで、届いた後のフレームが 0 B であること。ラスタのタイル（最上の段が届く前を含む）も同じであること（生の点は R3b2 の行の項目）。偽のバックエンドと D3D11（WARP）の両方で: 場所 −1 の画像の記録を描かず、例外も投げず、後の記録を止めないこと（PR #717 のレビュー）。決まり 3（Core）: 前に描いたビューに戻るフレームが、常駐の点・画像・命令の記録の配列とバックエンドの段を伸ばさず 0 B であること（拡大して戻る台本で、戻りのフレームを数える）。E2E（NativeAOT、§9 の「確保の決まり」）: Issue #528 と #580 の場面の 2 周目が 0 B であること。Issue #608 と #700 の場面の 1 周目の確保が、§8.5 の決まり 1 のできごとと決まり 3 で名を挙げた伸びだけで、段に分けた和がちょうど合うこと |
| 重なりと予算（R3b2） | ブロック（Core。行 R3b3、Issue #625 で部分の行の割合の規則に替えた）: 部分のブロックの点の数が、部分の行の割合から決まること。同じ行の数の部分 1・2・3・4・6・7・8・15・16・63・64 の層で 32,768・16,384・16,384・8,192・8,192・8,192・4,096・4,096・2,048・1,024・512（部分の数で決めていた規則と同じ値）。行の 9 割を 1 つの部分に、2 % ずつを 5 つの部分に置いた層（Issue #624 の場面の割合）で、大きい部分が 32,768、小さい部分が 1,024。割合がちょうど 1/4 の部分が 8,192 で（上に丸めない。4 行を 1 行ずつの部分に分けた層）、1/4 を超える部分が 16,384 であること（10 行を 3・3・2・2 行の部分に分けた層で 16,384・16,384・8,192・8,192）。割合が 1/64 以下の部分が 512 であること（割合 1/65・1/128・1/100,000 の式の値。部分が 64 を超えられるのは行 R3d3 から）。行のない部分が 512 で、どの部分も行のない層（$R$ = 0）が例外を投げず、どの部分も 512 であること。x か y が NaN の行が $r_i$ と $R$ に数えられること（行の半分が NaN の部分を持つ層）。行の数が 2^47 の 1 部分の式の値が 32,768 であること（積が `long` に収まる）。ファセットのパネルを増やしても部分のブロックの点の数が変わらないこと（8 カテゴリ × 6 パネルの、パネルごとに同じ行の数の層が 4,096。$R$ がパネルの部分の行の和であること。Issue #625 の 3 回目の決定 1）。ファセットのパネルごとに 1 部分の層（6 パネル、パネルごとに行の数の違う層）で、どのパネルの部分も 32,768 であること。同じ部分のブロックの点の数が、記録の範囲の境、求めるページの鍵、ページが持つ点の数のどれにも使われること（不ぞろいな 6 部分の層で、大きい部分の記録の範囲が 32,768 の倍数の境に、小さい部分の範囲が 1,024 の倍数の境にあり、求めるページの鍵がそれぞれの値を持つこと）。ブロックがページをまたがず、ページの最後のブロックが残りの点だけを持つこと。ブロックの点が、写しのそのブロックを歩幅 104,729 でたどった順に 1 度ずつ並ぶこと（行 R3a の行の「ページの点の並び」の項目は、1 部分の層のブロック 32,768 の並びに替える）。ズームとパンでブロックの点の数が変わらないこと。見えるブロック（Core、偽のバックエンド）: 記録の範囲が、画面にかかるセル（ビューを印の届く幅だけ広げた範囲にかかるセル）の点の範囲をブロックの境まで広げたものであること。中心がビューの外で印の半径以内にある点のブロックが、どれも記録に入ること（セルの箱ではなく、点の値から確かめる。ビューの縁から印の半径以内に、ビューにかからないセルの境がある画面を含む）。セルがページをまたぐとき、記録がページの終わりで切れること。ブロックの境で接する 2 つの範囲が 1 つの記録になること。記録の最初の点と点の数の和がページの 65,536 点を超えると `DrawResidentMarkers` が例外を投げること。1 ページの中の続くブロックが 1 つの記録にまとまり、全体表示では 1 ページ 1 つの記録になること（行 R3a の行の「画面にかかるページを丸ごと 1 回ずつ描くこと」の項目に替える）。離れたブロックが別の記録になること。`Clamp` の軸で、ビューの外のセルのブロックも描くこと。切り替え（Core、偽のバックエンド）: `Auto` の層が、キャッシュを使う全部のバイトの合計が予算を超える画面で密度になること（画面内の点の数がしきい値以下でも）。層の要るバイトが、見えるブロックを持つページの中身のバイトの和であること（見えるブロックだけのバイトではない）。合計が、前のフレームで使った密度タイルとラスタのタイルのバイトと、生の点で描く全部の層（図のほかのプロットの層を含む）の要るバイトの和であること。どの層も予算以下で合計だけが予算を超える 2 つの `Auto` の層（150 MiB ずつ）で、要るバイトの大きい層だけが密度になること。要るバイトが同じなら、プロットと層の番号の小さい層が替わること。合計が予算以下になったら、それより小さい層は替わらないこと。ラスタのタイルが予算の一部を使うフレームで、単独では予算以下の `Auto` の層が密度になること。予算の条件で密度になった層が、その層の要るバイトを足した合計が予算の 0.8 倍を下回ったフレームに、1 フレームに 1 層ずつ戻ること（Issue #680 の実装から、予測時間の小さい層から。この項目の場面では要るバイトも小さい）。密度タイルが付く前の確定のスナップショットで、最大のビンの見積もり（画面にかかる常駐のセルの点の数 ÷ 面積の最大。面積がビンより小さいセルはビンの面積で割る）を入れた予測時間が境目以上の層が密度になること。選ぶ水準のタイルがある画面で、見積もりが、タイルが付いた後の最大のビンを超えないこと（一様、塊、同じ位置に重なった点のデータ）。予測時間（Core）: 式の値が、§5.5.2 の「製品の計測（`Auto` の切り替えの式）」の表の画面内の点の数の上限・直径・最大のビンから、表の予測と 0.01 ms 以内で合うこと（表は書いた桁の係数の値を 0.01 ms に丸めたもの。`d6-uniform` の 12.17、`d12-n1e7` の 25.67 を含む）。16.7 ms に入らなかった 12 場面と分かれた 1 場面が、製品の係数と境目（14.1 ms）でどれも密度になること（`d4-s6.5` の 14.117 ms を含む）。生の点のままの 18 場面が、どれも境目を下回ること（最大は `d4-s7` の 13.773 ms）。当てはめに入れなかった 3 場面のうち、入らない 2 場面が密度で、入る 1 場面が生の点であること。点の数が 0 の層と最大のビンが 0 の層で、3 つ目の項が 0 であること。点の数が部分（ファセットのパネルを含む）の上限の和で、最大のビンが部分の最大であり、部分の最大のビンの和が大きくても最も大きい部分の値で決まること。印の面積が、形によらず直径（`Size` × 倍率）の円の面積であること。予測時間が境目ちょうど（14.1 ms）の層が密度で、それを下回る層が生の点であること。画面内の点の数の上限が `DensityThreshold` を超える層が、予測時間が境目を下回っても密度であること。粗いスナップショットの層が、式によらず粗い密度であること。最大のビンが、行 R3b1 が選ぶ水準の画面にかかるタイルの最大を 1 物理画素あたりにそろえた値で、濃さの上端と同じ値であること。帯: 予測時間が境目以上になったフレームに密度になり、境目の 0.8 倍（11.28 ms）を下回ったフレームに生の点に戻り、その間は前の描き方のままであること（境目ちょうどと 0.8 倍ちょうどを含む）。予測時間・点の数の上限・予算の 3 つがどれも戻る条件を満たすまで戻らないこと（1 つだけが帯の中に残る場面を含む）。覚えた描き方のない層が、帯の中の予測時間で生の点から始まること。機械の速さの倍率（Issue #632）: 倍率 2.0 で、参照機の予測時間が 7.05 ms を超える層（7.2 ms）が密度になり、下回る層（7.0 ms）が生の点のままであること。既定の 1.0 で今と同じ（7.2 ms で生の点）であること。記録の予測時間（`LastTime`・`LastTimeAtFourBins`）が、倍率を掛けた後の値であること。戻りも掛けた後で比べること（倍率 2.0 で参照機の 5.5 ms の層は、11 ms で 11.28 ms を下回っても、4 倍のビンの予測時間が 14.1 ms 以上で戻らない。倍率 4.6 で 2.5 ms の層は 11.5 ms で帯の中に残り、2.4 ms の層は 11.04 ms で戻る）。実行中に変えると、次のフレームで仕様を変えずに記録し直し、覚えた描き方を新しい値で判定し直すこと（密度の層が 1.0 に戻すと生の点に戻る）。同じ値では記録もフレームの要求もしないこと。マウスだけのフレームのために残したプロットを使わずに描き直すこと。点の数の上限と予算の条件に掛けないこと（倍率 0.5 でも、点の数が上限を超える層は密度。倍率 0.5 と 2.0 で、予算で替わる層と残りの合計が 1.0 と同じ）。ヘッドレスの 1 枚の図、図、図の各プロットの計画とエンジンの計画が、バックエンドの値を読むこと（行 R3b4 から。行 R3b2 では値を置いた）。0・負・NaN・正と負の無限大が `ArgumentOutOfRangeException` で、値が変わらないこと（行 R3b4 から `FrameTick` と `HyperPlotView`。行 R3b2 では `HeadlessRenderer`・`PlotEngine`・`HyperPlotView`。破棄したビューは何もしない）。水準の境: 密度で描いている層が、予測時間が 11.28 ms を下回っても、最大のビンを 4 倍にした予測時間が 14.1 ms 以上なら戻らず、どちらも下回ったフレームに戻ること（5e6 点で 3 つ目の項が 6.665 ms の層は、予測時間 11.28 ms、4 倍にした予測時間 15.75 ms で戻らない。製品の計測の `d6-n5e6-s6` の値で戻らず、`d6-n5e6-s7` と `d6-n5e6-s8.49` の値で戻る）。最大のビンが ρ と 4ρ の間を 1 フレームごとに行き来する層（点の数は同じ）が、どの ρ でも、密度と生の点を行き来しないこと。生の点の層は、最大のビンが上がって予測時間が 14.1 ms 以上になったフレームに密度になること。密度タイルが付く前の見積もりの最大のビンでも、同じ条件で戻ること。`Points` と `Density` の層がどの条件も見ないこと。式の計算が確保しないこと。ファセットのパネル（Issue #600 の実装）: 層の描き方がパネルをまたいで 1 つで、全部のパネルの点の数の和の予測時間が境目以上、1 つのパネルの分は境目未満の層が、どのパネルでも密度になること。重なる層の和（Issue #563）: 1 つのパネルの 2 つの `Auto` の層で、層ごとの予測時間はどちらも境目未満、固定の項を 1 回だけ数えた和が境目以上なら、予測時間の大きい層だけが密度になり、もう 1 つは生の点のままであること（予測時間が同じなら層の番号の小さい層が替わる）。固定の項を 2 回数えると境目以上、1 回なら境目未満の 2 層が、どちらも生の点のままであること。点の数の上限がどちらも `DensityThreshold` 以下で、和がそれを超える 2 層で、点の多い層が密度になること。2 層の `DensityThreshold` が違うときは、小さい値と比べること。点の数の和で替えた後に残った層で時間の和を見ること（点の数で替えた層の項が時間の和に入らない）。`Points` の層と `Density` の層は、重なっても和に入らないこと。図の別のプロットの層は点の数の和に入らないこと（Issue #680 の実装までは時間の和にも入らない。実装からは時間の和に入る。下の「tick の時間の和」）。2 層のファセット（6 パネル）で、和で選ばれた層がどのパネルでも密度になること。戻り: 単独では戻る条件を満たす密度の層が、戻したときのパネルの和が帯の下端（11.28 ms）以上なら戻らないこと。2 層を両方戻しても条件が成り立つ画面で、1 フレームに 1 層ずつ、予測時間の小さい層から戻ること。4 倍の条件が和の全部の層の最大のビンに掛かること（戻す層の 4 倍だけでは 14.1 ms 未満、ほかの層も 4 倍にすると 14.1 ms 以上になる画面で戻らない）。細部（Issue #650）: 点の数が同じ 2 層では層の番号の小さい層が密度に替わり、$\hat{T}$ が同じ 2 つの密度の層では層の番号の小さい層が先に戻ること。単独では戻る密度の層が、戻したときの点の数の和が上限の 0.8 倍以上なら戻らないこと。戻りの時間の条件が、ほかの層の項も足した和で見られること（単独の時間と 4 倍の和は境目未満、時間の和だけが 11.28 ms 以上の 2 層で戻らない。点の項だけで 9 ms の層は画面に約 1.5e7 点を要るので、層の値を走査の後の形で置く internal の口で作る）。ある層の部分の索引が 1 つのパネルでまだできず、パネルの層がそろわないフレームで、層を戻したパネルが同じフレームにもう 1 層を戻さないこと（ワーカーの 4 つ目の索引の構築を止めた 2 パネルのファセット）。和が境目ちょうどのとき: 時間の和が 14.1 ms ちょうどで密度になり、戻りの時間の和が 11.28 ms ちょうど、4 倍の和が 14.1 ms ちょうど、点の数の和が上限の 0.8 倍ちょうどのどれでも戻らず、どれもわずかに下なら戻ること（PR #654 のレビュー）。2 つ以上のパネルにある層が、どのパネルの和でも条件が成り立つときだけ戻ること（パネルを読む順によらない）。機械の速さの倍率が和の全体に掛かること（倍率なしの和が 7.14 ms、倍率 2.0 で各層は 14.1 ms 未満の 2 層で、倍率 2.0 で 1 層だけが密度になり、1.0 ではどちらも生の点）。和で層を両向きに替えるフレームが、温まった後に確保しないこと。記録の前の走査（同じ）: クランプする軸でも、見積もりがビューにかからないセルを読まないこと（ビューの外の濃い塊が見積もりに入らない）。生の点のフレームの最大のビンが、密度で描けば濃さの上端になる値であること（行 R3b1 の格子の 3 つの画面の 20/9、5/144、17/576）。`Points` と予算（Core、偽のバックエンド）: 画面に要るバイトが予算を超える `Points` の層が、見えるどのブロックからも、先頭の同じ割合の点を描き、Morton の順の先頭のページだけを描かないこと（行 R3b1 の行の「入るページだけ描いて暫定であること」の項目に替える）。割合が、残りの予算 ÷ `Points` の層の要るバイトの合計を、等比の段（1、1/2、1/4、…、1/512）に切り下げた値であること（f が 1・0.99・0.5084・0.5・0.0224・1/512・1/512 より少し下で、段が 1・1/2・1/2・1/2・1/64・1/512・描かない）。2 つの `Points` の層で同じ段になること。`Auto` の層が全部密度になってから間引くこと。残りの予算が 0 以下なら点を描かないこと。要るバイトが、間引く前のページの中身の全部のバイトであること。段 s のページが、各ブロックの先頭 ⌊s × ブロックの点の数⌋ 点をブロックの順に持ち（最後のブロックと、512 点のブロックの段 1/512 を含む）、その点が段 1 のページの同じブロックの先頭と同じであること。`Points` の層のページが持つバイトの合計が、どの段でも残りの予算を超えないこと。キャッシュの使うバイトと追い出しが、持っている先頭のバイトで数えられること。`Auto` の層のページがいつも全部の点を持つこと。描く点が、持っている段と求める段の短いほうであること（持っている段が長いページと短いページ）。段が同じページの続くブロックが 1 つの記録にまとまること。送り直し: 求める段が上がったページが同じ場所で作り直されること（同じページを 2 つの段で持たない）。送り直しの間も全部のブロックに点があること。持っている段が長いページが、キャッシュの空きが 1 フレームの送りより少ないときだけ作り直されること。新しいページと送り直しを合わせた 1 フレームの送りが 4,194,304 B を超えず、同時に読む送り先が合わせて全部の点のページ 10 枚分（7,864,320 B）までであること。同時に読む量（Issue #682）: 全部の点のページは 10 ページ、段 1/2 のページは 20 ページを同時に求め（7,864,320 B）、その次は求めないこと。2 つのプールの索引の求めが、合わせて 10 ページ分のバイトまでであること（写しの最後の短いページは、2 のべきに切り上げた単位で数える）。送り先が 128 点の単位の 2 のべきの塊で重ならず、木をまたがず、5,120 個の 1 単位の塊（段 1/512 のページ）で領域が満ち、返した塊が隣と合わさってページ 1 枚に戻ること（buddy の単体）。種を固定した 2 万歩の取り出しと返しが、単位ごとの使用の表のモデル（倍数の位置の最も小さい空き）と毎歩で一致し、全部を返すと 10 本の木が満杯に戻ること。二度の返しと、違う大きさの返しが、Release でも例外になること（PR #693 のレビュー）。プールの破棄が空けた読みの場所を、同じフレームの求めが使えること。12 本のワーカーのプールで、同時に読むのが並べ替えの元の 10 枚の 10 本までで、元がなくて読みを取れなかった別のプールのワーカーが、元が返ると起こされて読むこと（見張りの時間つき）。段 1/2 の 31 ページを求め続けるフレームが、0 B、10 ページ、10 ページ、10 ページ、残りの 1 ページを送ること（1 フレームおきに 0 B にならない）。送り先に空きのない求めが、譲る読みを空くまで 1 つずつ取り下げること（全部の点の新しいページの読みが、段 1/2 への多くの点への送り直しの読みを 3 つ取り下げる。1 つ目の半ページは、隣をワーカーが読んでいるので合わさらず、2 つ目と 3 つ目が合わさる。残った半ページを、段 1/2 の次の新しいページが取り下げずに取る）。最初の求めの後、段 1/2 のページを読んで送るフレームが確保しないこと（Zero-Alloc）。何も置いていないページの読みが、多くの点への送り直しより先に求められ、少ない点への送り直し（空きのないキャッシュの長いページ）が、何も置いていないページの読みより先に求められること（Issue #674）。読んでいる間に段が変わった読みが、求めたときの段のまま送られ、その後に送り直されること。すでにページを置いた場所では、読んでいる間に求める段が逆の側に変わった送り直しの読みが送られず、いまの段で読み直されること（PR #683 のレビュー）。比 √2（半分までの段が 2 つ）のページが、各ブロックの先頭 ⌊2^(−s/2) × n⌋ 点を持つこと（段 1 で 512 点のブロックが 362 点、32,768 点のブロックが 23,170 点）。点を描かない段の層が、f の 0.8 倍が 1/512 に届くと段に戻ること。帯が持つ段が、層の `Draw` が替わると忘れられること。破棄した計画の `Points` の層が、残る計画の f に入らないこと。送り直しの途中（持っている段が短いページ）のヒットテストの答えが暫定であること。帯: 求める段が、f がその段を下回ったフレームに下がり、f の 0.8 倍が上の段以上になったフレームに上がること（f が段の境の前後を 1 フレームごとに行き来しても、送り直しが 1 度だけであること）。暫定の印: 持っている先頭が求める段より短いブロックが見える間だけ立ち、全部がそろったフレームに消えること。段が 1 より小さくても、そろっていれば立たないこと。ヘッドレスの `Render` が、送り直しを待って、求める段で描くこと（空きが 1 フレームの送りより少ないときの長いページの送り直しも待つこと）。密度に戻らないこと。前のリストを描く計画が、送り直しを待つページを持つ間は記録し直すこと（図の変わらないプロットや、同じキャッシュを分け合うほかの計画が長いページを持ち続けて、後に描く計画のページが置けないままにならないこと）。予算が満ちたかの判定が、求める段のページのバイトで見ること（段 1/512 の 4 ページが、予算 6,144 B にちょうど入ること）。読むだけの値 `PointFraction`（`HeadlessRenderer`、`PlotEngine`、WPF の `HyperPlotView`）: 間引いていなければ 1、最初に描くまで 1、最後に記録したときの全部の `Points` の層の段の最小（図では全部のプロットの最小で、帯の中で段の違う 2 つのプロットの 0.5 と 1 から 0.5）、点を描かない段では 0、同じバックエンドのほかのエンジンの段が入らないこと、ビューの値がエンジンの値であること。1 つの LRU（Core）: 点のページの求めが、今のフレームで使っていない密度タイルとラスタのタイルも古い順に追い出し、密度タイルとラスタのタイルの求めが点のページも追い出すこと。今のフレームで使ったものは追い出さないこと。変わらないプロット（Core、送ったページと面を場所ごとに持つ偽のバックエンド。Issue #636）: 図の中で変わらないプロットが、点のページを持つリストを記録し直さずに保ち、ほかのプロットのページの求めの後も、そのリストが描く点の中心（持っているページから、印のシェーダーと同じ式で求めた値）が変わらないこと。そのプロットの要るバイトが予算の合計に入り、単独では予算以下のほかのプロットの `Auto` の層が密度になること。予算がそのプロットの `Auto` の層を密度に替えたフレームに、そのプロットが記録し直して密度を描くこと。パネルの和が 1 フレームに 1 層ずつ戻す層を持つ変わらないプロットが、戻すフレームごとに記録し直すこと（ファセットの 2 パネルでは、パネルごとの和に入ること）。ラスタのタイルを持つリストも同じで、ほかのプロットのページと密度タイルとラスタのタイルの求めの後も、記録し直さずに同じ面を描くこと。1 つのキャッシュを 2 つのレンダラーが使い、ほかのレンダラーがページを追い出した後に変わらない計画を描くと、記録し直して同じ点を描き、追い出されていなければ記録しないこと。キャッシュ（Core）: タイルの場所・色の表の行・点のページの場所が、空けた後（表の行は別の色の表を入れた後）と装置が失われた後に、前に覚えた番号のものを持たないと答え（番号を覚えたのと同じフレームの中で空けたときを含む）、空けた後に取り直した場所はその後の番号のものを持つと答えること。走査する層だけを持ち、リストに何も描かない変わらないプロットも、前の走査で予算に入ること。読み出し（Core）: フレームのスレッドが `ReadBlock` を呼ばないこと（メモリの上の写しとメモリマップの写しの両方）。求めたページが、ワーカーが読み終えた後のフレームで送られ、1 フレームに 5 ページまでであること。ワーカーの読みを止めた試験で、フレームが待たずに暫定の印つきで描くこと。読みの仕事が、スナップショットの索引のプールに、プールごとに 1 度だけ登録され、ページを求めても登録が増えないこと。キャッシュを捨てると（キャッシュを作った持ち主の破棄）登録が外れ、切り離したキャッシュは読みを求めないこと。求めた・読んでいる・読み終えたページが、プールの違う 2 つのプロットを合わせても 10 を超えず（各プールのワーカーは、自分のプールの索引のページだけを読む）、11 個めの求めが次のフレームに回ること。ステージングが 15,728,640 B のまま伸びないこと。次のフレームで求められなかった「求めた」ままの読みが取り下げられ、読み終えたページのうち求められていないものが送られないこと。読みの途中で計画がスナップショットを手放しても（`Release`）、計画も索引の `Dispose` も待たずに戻り、読みが終わるまで写しが解放されず、読み終えたページが送られないこと。装置が失われた後に読み終えたページが送られず、次のフレームで読み直されること。2 本のワーカーが同じ読みを取らないこと（数百回競わせる）。プールの `Dispose` が処理中の読みの終わりを待ち、求めたがワーカーが取っていない読みは場所を空けて終わり、層を失敗にしないこと。破棄したプールの索引のページを求めても、読みの場所が「求めた」のまま残らず、読みの待ちが戻ること（見張りの時間つき）。切り離したキャッシュの読みの待ちが戻ること。手放した読みの場所が、スナップショットを持ち続けないこと。予算に入らないページのある画面のヘッドレスの `Render` が、入るページだけを送って戻ること。ヘッドレスの繰り返しの 1 回が記録をしなかったら、空回りせずに戻ること（見張りの時間つき）。回の数の上限（Issue #688）: 上限を 2 にした待つ `Render` が、2 回で例外なしに戻り、上限の印を立て、`PointFraction` が上限を置かない `Render` と同じ値であり、次の `Render` が残りのページだけを送って全部をそろえること（1 枚の図と図の両方。見張りの時間つき）。上限の値が 8 × ⌈予算 ÷ 7,864,320 B⌉ + `Auto` の層の数 + 2 であること（図では全部のプロットの層を足す。既定の予算で `Auto` 1 層なら 283）。予算いっぱいのページを送る `Render` が上限に届かずに終わること。戻りの予算の条件（`Nominate` の `Needed < room`）を外した変異で、`PointBudgetTests.Back_FewestBytesFirst_WhileUnderEightTenths` が止まらずに上限で戻って失敗すること。読みの例外: 読みが例外を投げたら、層が失敗になり（`WorkFailed` を 1 回、暫定の印を立てない）、次に記録するフレームで読みの場所が空き、ヘッドレスの `Render` がその例外を投げ直すこと。ヘッドレスの `Render` が、ワーカーの読みを待って全部のページを送ってから描き、呼び出しのスレッドで `ReadBlock` を呼ばないこと。ヘッドレスの待ちが、読み終えて断っていないページがあるときに、もう 1 回を求め、ページを送ってなお届かないページのないときに、求めないこと。読みのあるフレームと、ページを受け取るフレームが、温まった後に確保しないこと。セルの表（Core）: 層の部分のセルの合計が 131,072 を超えないこと（上限を小さくした internal の口で、部分の取り分が行数の比 1 + ⌊(上限 − p) × nᵢ ÷ N⌋ であり、取り分が 0 になる小さい部分のある層でも、どの取り分も 1 以上で和が上限以下であり、取り分ちょうどの部分は止めず、取り分を超える部分はセルの数が取り分以下になる最も深い段のセルで止まり、セルが写しの全部を重ならずに覆うこと。止めたセルが、止めない索引のセルを、その段の祖先ごとにまとめたものであること。部分ごとではなく合計で数えること）。セルの表のバイトが `FrameUpload` に数えられず、表を送るフレームでも 5 ページを送ること。予算が満ちたフレーム（Core）: 追い出せる場所がないフレームで、`PointPages.Request` が 2 回目からの求めに場所を探さずに −1 を返すこと（internal の数え口で、探した回数が見えるページの数によらないこと）。そのフレームの求めが読みも求めないこと。次のフレームでは、また探すこと。キャッシュを分け合う計画（Core、`NullBackend`。Issue #656）: tick の数え方: 1 つのキャッシュの 2 つの計画を A、B、A、B と描くとキャッシュのフレームが 1、1、2、2 に、A、A で 1、2 に、A、B、B、A で 1、1、2、2 に進むこと。図のプロットの記録がフレームを進めず、図が 1 つの計画と数えられること。マウスだけのフレームで残したプロットを写すフレームが、フレームに入らないこと。記録せずに前のリストを描く計画が、項目に今のフレームの印を付け直し、同じ tick に後から描く計画の求めがそれを追い出さないこと。読み（試作の `ReadCancellation_TwoEnginesInTurn` を求める形にしたもの）: 予算の中の 2 つのエンジンを 1 tick に A、B の順に描くと（B は毎 tick ビューが動く線と、ビューを止めた `Points` の 3 ページの 2 通り）、A の暫定の印が、A だけを描いたときと同じ tick の数で消えること。2 通り目の B の印は 1 tick 遅れて消えること（A と B が同じ tick に 3 ページずつ求め、1 tick の送り 4,194,304 B に 786,432 B のページは 5 枚しか入らず、B の最後のページは次の tick に送られる。§5.5.2 の「1 tick に送る量」）。読みがページの数（3 と 6）を超えないこと。数える前に両方の索引ができるのを待ち、A と B が確定のスナップショットを同じ tick に走査するようにする（待たないと、密度のタイルを作り終える時機と、確定のスナップショットを出す tick をプールが決め、数が揺れた。Issue #702 の 1、PR #703）。描くのをやめた計画の「求めた」読みが、描かなかった tick の次の tick の初めに取り下げられること。予算の合計（試作の `TileBytesLastFrame_IsAnotherRenderersTiles` を求める形にしたもの）: 場面 P（予算 7 ページ、P の `Points` の 5 ページの後に Q の `Auto` の 4 ページ）で、Q の合計が 9 ページで、Q が密度になり、Q の密度タイルが面 5 枚以下の画面で P のページが追い出されないこと。場面 T（予算 22 ページと 1 面、A の 1,024 × 1,024 のラスタの後に B の `Auto` の 22 ページ）で、最初のフレームの B は生の点で、次のフレームに A のタイル 5 面（1,331,280 B、1.27 MiB）が B の合計に入って B が密度になり、暫定の印が消えること。A を描かなくなって静かになると、B の合計に A のタイルが入らないこと。予算の中で交互に描く 2 つのエンジンが、暫定の印を消すこと。合わせて予算を超える 2 つのエンジン（A の小さい `Auto` の層を先に、B の大きい `Auto` の層を後に描く）で、B の層が密度になり、A の層が生の点のままで、両方の暫定の印が消えた後の 100 tick の間、どちらの記録の回数も増えず、印がまた立たないこと。大きい層が先に描く計画のものでも、後に描く計画の層が替わること（替えるのは描いている計画の層だけ）。静かな計画: 2 tick 描かない計画の要るバイトが、ほかの計画の合計に入らず、ほかの計画の `Auto` の層が戻りの条件で生の点に戻ること。追い出された静かな計画が、次に描くときに記録し直して、同じ点を描き、また合計に入ること。追い出されていなければ記録しないこと。計画の破棄: 破棄した計画が登録から外れ、次の決めから合計に入らないこと。登録の番号が使い回されないこと。1 tick に送る量（試作の `FrameUpload_PerCacheFrame` を求める形にしたもの）: 1,280 × 1,280 のエンジン 2 つに 2,048 × 2,048 のラスタを描く台本で、どの tick の送りも 4,194,304 B を超えず、入らなかったタイルが次の tick に送られて、どちらのエンジンも暫定の印を消すこと。`Sent` の後も、同じ tick の送りの数が戻らないこと。同じ値のときの順: 2 つの計画の層が、プロット 0・パネル 0・層 0 で同じ鍵を持つとき、パネルの点の数の和が計画ごとに分かれること（点の数の上限がどちらも `DensityThreshold` 以下で、足せば超える 2 層が、どちらも生の点のまま。Issue #680 の実装までは、時間の和も同じく分かれ、単独では $\hat{T}$ が 14.1 ms 未満で足せば超える 2 層が、どちらも生の点のまま。実装からは、時間は下の「tick の時間の和」で足す）。要るバイトが同じ 2 つの計画の層で、番号の小さい計画の層ではなく、描いている計画の層が替わること。機械の速さの倍率: 予算の合計と替わる層が倍率によらないこと（行 R3b4 から倍率はバックエンドに 1 つなので、項目は R3b4 の行の「倍率」に移した）。予算が満ちたフレーム: 同じ tick に先に描いた計画が満ちたと決めた後、後に描く計画の常駐していないページの求めが、場所を探さずに −1 を返すこと。次の tick には、また探すこと。キャッシュを分け合う計画の f（6 本目、Issue #674）: 予算 10 ページで 9 ページずつの `Points` の層を持つ 2 つのエンジンが、A、B と B、A のどちらの順でも f = 10/18 で段 1/2 を描き、2 つのプロットの図と同じ段であること。落ち着いた後の 100 tick で、記録の回数、段、送り直しの数が変わらず、暫定にならず、送りが 0 であること。落ち着くまでのどの tick の送りも 4,194,304 B を超えないこと。片方だけで予算を超える 12 ページずつの 2 つの計画が、どちらも段 1/4 で全部のページを描くこと。静かになった計画（24 ページ）の `Points` の層が、ほかの計画（6 ページ）の f に入らず、ほかの計画が帯を越えて段 1 に上がり、そのページが送り直されること。ある tick に段のページが置けない計画（予算 7 ページを 7 ページの計画が使う後の 2 ページの計画）が、その tick だけ暫定で、先の計画が段を下げてページを作り直した後に印が消え、その後の 50 tick は暫定にならず、先の計画は一度も暫定にならないこと。tick の時間の和（Core、`NullBackend`。Issue #661。層の項は、重なる層の和の項目と同じく、層の値を走査の後の形で置く internal の口で作る）: 2 つの計画（A、B の順）の層が、単独の $\hat{T}$ はどちらも 14.1 ms 未満（9.86 ms と 9.84 ms）で、固定の項を tick に 1 回数えた和が 14.1 ms 以上のとき、最初の tick に B の層だけが密度になり、A の層は生の点のままで、その後の 100 tick の間、どちらの描き方も記録の回数も変わらないこと。描く順を B、A に替えても、替わる側が入れ替わらないこと。固定の項を計画ごとに数えると 14.1 ms 以上、tick に 1 回なら 14.1 ms 未満の 2 つの計画の層が、どちらも生の点のままであること。替える順: 描いている計画に生の点の層が 2 つあるとき、$\hat{T}$ の大きい層から替わり、$\hat{T}$ が同じなら鍵の小さい層が替わること。ほかの計画の値だけで 14.1 ms 以上のとき、描いている計画の層が全部密度になり、ほかの計画の層は替わらないこと。和に入らないもの: ほかの計画の `Points` の層、`Density` の層、密度で描く `Auto` の層の項が和に入らないこと。2 tick 描かない計画の値が和に入らず、ほかの計画の密度の層が戻りの条件で生の点に戻ること。点の数: ほかの計画の層の点の数が、点の数の和に入らないこと（上の「同じ値のときの順」の項目）。図とファセット: 図の 2 つのプロットの層（単独では境目未満、足すと以上）で、$\hat{T}$ の大きい層だけが密度になること。2 層のファセット（6 パネル）の層が、和に 1 回だけ入ること（層の項を 6 回数えると境目以上、1 回なら未満の画面で、どちらも生の点のまま）。最後の値: 計画が決めの終わりに書く 2 つの値（生の点の `Auto` の層の項の和と、4 倍の項の和）が、固定の項と倍率を含まないこと。層を走査しなかったフレームで 0 になること。決めの前に `Render` が例外を投げたとき、前の決めの値が残ること。戻り: 単独では戻る条件を満たす描いている計画の密度の層が、ほかの計画の値を足した和が 11.28 ms 以上なら戻らないこと。4 倍がほかの計画の値にも掛かること（ほかの計画の 1 倍の値では 4 倍の和が 14.1 ms 未満、4 倍の値では以上になる画面で戻らない）。図の 2 つのプロットの、どちらも戻れる密度の層が、1 フレームに 1 層ずつ、$\hat{T}$ の小さい層から戻ること。和が境目ちょうどのとき: tick の和が 14.1 ms ちょうどで密度になり、戻りの和が 11.28 ms ちょうど、4 倍の和が 14.1 ms ちょうどでは戻らないこと。1 tick の遅れ: A、B の順の tick で、B の層の項を tick t に変えると、tick t の A の決めは B の tick t − 1 の値を読み、tick t + 1 の A の決めが新しい値を読むこと。倍率: R3b4 の行の「倍率」に移した（行 R3b4 から倍率はバックエンドに 1 つで、倍率の違う 2 つの計画はない）。Zero-Alloc: 2 つのエンジンを交互に描く台本（予算の中と、合わせて予算を超える場面）が、温まった後に確保しないこと。tick の和で層を両向きに替える 2 つのエンジンの台本も、温まった後に確保しないこと。WARP（D3D11）: 見えるブロックだけを描いた拡大の画像が、同じページの全部のブロックを描いた画像（internal の口）と同じ画素であること（1 部分と 8 部分）。ビューの右と下の縁から印の半径以内に、ビューにかからないセルの境がある画面で、見えるブロックの画像が、丸ごとの画像と同じで、同じ点を CPU の道で描いた画像と 1 チャネル 6 以内で合うこと（1 部分と 8 部分。丸ごとの形は同じセルの判定でページを選ぶので、CPU の道と比べる）。スロット −1 の記録が何も描かず、後の記録を止めないこと。Zero-Alloc: 拡大とパンの台本（ブロックの範囲が毎フレーム変わる）、切り替えをまたぐ台本、予算を超える `Points` の層、不ぞろいな部分の層の生の点のフレーム（部分ごとのブロック。行 R3b3）（ラベルは先に整形し、数える前にガベージコレクションを入れる）。GPU の先行（Issue #677）の項目は、tick の物の項目とともに R3b4 の行に移した（行 R3b4、Issue #710）。PR #705（Issue #686）の実装の試験の細部（行 R3b4 の前の形。tick の印を持たず、呼ばれる順で tick を見分け、どの `RenderFrame` も飛びうる。行 R3b4 の行の「飛ばすもの」が印を渡す形に直す）: 喪失の後と破棄の後に 0 を返すこと。エンジンが tick を飛ばしている間にデバイスを失うと（`GetData` が `DXGI_ERROR_DEVICE_REMOVED` を返す場合と、「まだ」と答え続けて `GetDeviceRemovedReason` が `DXGI_ERROR_DEVICE_REMOVED` を返す場合）、飛ばす `RenderFrame` が `GpuDeviceLostException` を投げ、数が 0 になり、次の `RenderFrame` が描くこと（PR #705 のレビュー）。喪失の後に `BeginFrame` が作り直したフレームは、作り直した描画先を塗る命令を送るので 1 と数えられること（Issue #686 の実装で決めた細部）。命令を送る口（`CreateRenderTarget`・`Clear`・`ReadPixels`・`Draw`・`Copy`、写しの型 2 つの作成と `Present`）のどれも、それだけでいちばん外のフレームの組を始め、そのフレームが 1 と数えられること。2 つのエンジンが組を止めた WARP のバックエンドで tick を飛ばし続ける台本が、温まった後に確保しないこと（`JoinTick` から `FramesInFlight` の読みとデバイスへの問いを通る）。組を止める差し込み口は、イベントの問い合わせを `GetData` で読んだ後に、その答えを「終わっていない」に変える（読みを飛ばさない）。数の読みが喪失を見つけて投げると、`RenderFrame` が投げ、`LastFrameSkipped` が偽で、描く tick の番号が変わらず、次の `RenderFrame` が数を読み直して描くこと（前の決めに加わって飛ばさない）。`InputScript` のステップを tick とし、飛ばしたフレームを次のステップが描くこと、数が 2 のままのステップでは 1 ステップに 1 回だけ呼び（求めはステップごとに 1 回）、`Run` が飛ばしたまま戻ること。GPU が 1 tick に 1 フレームだけ終える偽のバックエンドで 600 tick 回し、A と B の飛ばした tick の数がどちらも 299 であること（tick 0 と 1 が描き、tick 2 から飛ぶ tick と描く tick が交互に来る。偽のバックエンドの規則から数えた値）。条件が成り立つまで回すループ（`Coarse_MatchesBaseline`、`SelectionRenderTests` の暫定の印が消えるまでのループ、`RawPoints_ViewDrawnBeforeItsPagesArrived_AllocatesNothingWhenDrawnAgain` のパンのループ）は、飛ばした tick が求めを残し、条件を変えないので、条件が前のフレームのまま偽なら回り続ける。ただし、ビューを変えた直後の 1 回目が飛ぶと、前のビューで真になった条件を読んで抜ける（`RawPoints_ViewDrawnBeforeItsPagesArrived_AllocatesNothingWhenDrawnAgain` のパンのループは、前の四分の一の `MissedPages` が偽のまま抜け、四分の一を描かなかった。Issue #686 の実装の WARP の実行。`SelectionRenderTests` の選択の後の 1 回目も同じ形）。そこで、WARP でエンジンを回すテストは、`RenderFrame` を、飛んだ間は呼び直す助け（`EngineFrames.Draw`）で呼ぶ（Issue #686 の実装で直した、2026-11-29）。上限に届く数のビュー（1 tick の送りがドライバの上限に届く数。参照機の目安で WPF 約 31、エンジン約 63）で UI のスレッドが待つ時間は、試験にしない（PR #684 のレビューの nit 4。Issue #686 の実装で決めた、2026-11-29）: 上限は参照機のドライバを観察した値で、ドライバの文書にない。試験は WARP と CI のランナーの基本の表示ドライバで走り、待ちが起きる送りの数と待つ時間はそのドライバの値になるので、参照機の待ちを試験では確かめられない。§5.3 の「残る待ち」の限界として書き、参照機の計測（§9）で見る。`LastFrameTime` の番号の飛び（同じ nit 5）: `FrameTests.Poll_GpuSixtyFourFramesBehind_TimesEveryFrame` は、エンジンを使わず、どのフレームも命令を送るので、番号は続き、前提は崩れない。E2E の場面のうち、GPU 時間をフレームの番号の差でフレームに当てるもの（`ViewsScene`・`SelectionScene`・`DensityScene`、`PointsScene` と `ShareScene` の 1 フレーム 1 行の表）は、飛ばした tick があると時間を別のフレームに当てる。行 R3b4 で直した: 選択の場面と `views` の場面は、時間が届く時機から決める較正をやめ、各 `RenderFrame` の前に `D3D11Backend.FramesBegun` をそのフレームの GPU の番号として記録し、届いた時間をその記録でフレームに戻す（Issue #641、PR #750）。`DensityScene`・`ShareScene`・`PointsScene` は、それより前からフレームの数で対応を決めていた（PR #750 の調べ）。まだフレームを描いていないエンジン（PR #705 のオーナーの決定、2026-12-05）: 数が 2 の偽のバックエンドで、作ったばかりのエンジンの最初の `RenderFrame` が描き（記録が 1 回、`LastFrameSkipped` が偽）、描く tick を 0 から 1 に進め、その後の `Describe`・`HitTest`・`CurrentView` が答え、次の `RenderFrame` が飛ぶこと。別のエンジンが飛ばすと決めた tick に新しいエンジンが加わって最初のフレームを描き、tick の番号を変えず、次のフレームで tick を進めて飛ぶこと。WARP の本当の数で、組を止めて数を 2 以上にしたバックエンドに作ったエンジンの最初のフレームが描いて 1 と数えられ、`Describe` と `HitTest` が答え、次のフレームが飛ぶこと。WPF の `AccessibilityTests` のシーンは、飛んだ tick を時間（60 秒）で区切って描き直し、描けないまま終われば失敗する。画面の中の最大のビン（Core、Issue #572）: タイルのブロックの最大が、ブロックごとのビンの最大であること（全部の形のデータの総当たりと比べる）と、タイルの目次と見積もりのバイトがブロックの最大の 2,048 B を含むこと。`DensityTile.LargestIn` が、範囲にかかるブロック（16 ビンの単位に広げる）の最大を返し、ブロックの手前で止まる範囲がそのブロックを入れないこと。画面の外のブロックの濃い塊が、密度の上端 m（祖先のタイルから描くセル）と `Auto` の最大のビンのどちらにも入らず、塊のブロックが画面にかかると入ること（両方が同じ値）。`Auto` の層が、塊の外で揺れるビューで生の点のまま（$\hat{T}_4$ が境目未満）で、塊が画面に入ると密度になり、出ると戻ること。粗いスナップショットの m が、画面にかかる粗い密度のブロックの最大であること。タイルが付く前の見積もりが、画面にかかる常駐のセルから取られ、画面の外の塊のセルが入らないこと。画面の端のセルが自分のタイルのブロックを読み、ビューの最初のビンを切り下げ、最後のビンを切り上げること、ブロックとセルの境にちょうど重なるビューが境の先のブロックを入れないこと、データの外のビューと、タイルの空の帯の中のビューで 0 になること、log・`Clamp`・反転の軸でも同じであることを、密度の上端 m と `Auto` の最大のビンの両方で、データから数えたビンの値と比べる |
| クランプする軸の端の山（R3b3、Issue #712） | 数え方（Core）: §5.5.2 の「クランプする軸」の「数え方」の 4 つの値が、点を 1 つずつ数えた参照（点ごとに、x と y がビューの中か、下か、上かを分ける）と比べて、次のとおりであること。x だけ、y だけ、両方をクランプする層と、クランプしない層で、一様な点と、1 つの角に寄る塊の点を使う。$n_\mathrm{in}$ はビューの中の点以上で、クランプしない層の今の上限と同じ値。$n_\mathrm{e}$ は辺の山の点以上、$n_\mathrm{c}$ は角の山の点以上で、1 つの軸だけのときは 0。$n_v$ は、両方のときは `PointCount`、1 つの軸のときは $n_\mathrm{in} + n_\mathrm{e}$ で、描く点以上であること。ビューの端がデータの範囲の外にある側の帯を数えないこと（範囲の端までパンしたビューで、その側の辺の山が 0）。帯の水準が、帯の長い辺が切るセルの数をその向きのビューの画素の数以下にする最も深い水準で、ビューの水準より深くないこと（例の 100 倍の拡大で水準 11、幅をデータの範囲の 1e-4 にしたビューでも、長い辺が切るセルが画素の数以下）。予測時間（Core）: 式の値が、手で計算した $1.56 + 6.11\,n_v + 0.0690\,n_\mathrm{in}\,A\,\rho^{0.37} + 41.17\,n_\mathrm{c} + 0.2107\,n_\mathrm{e}\,A$ と合うこと。重なりの項が $n_\mathrm{in}$ だけに掛かること（外の点の多いクランプの層で、$n_v$ に掛けた値と違う）。クランプしない層の値が、行 R3b2 の式のままであること。$\hat{T}_4$ が重なりの項だけを $4^{0.37}$ 倍にすること。パネルの和、tick の和、計画の最後の値 $U$・$U_4$、クロックを追う比のフレームの見積もりに、端の山の項が入ること。切り替え（Core、偽のバックエンド）: 画面の中の点が少なく、角の山が重いクランプの層が、時間の条件で密度になること（直す前の形では生の点のまま）。外の点を足すと `DensityThreshold` を超える層が、点の数の上限で密度になること。密度と $\rho$ が画面の中の点だけを数えるまま（行 R3b1 の「クランプする軸」の試験のまま）であること。確保（Core）: 帯を数える走査が、定常で確保しないこと（ゼロアロケーションの試験に、両方の軸をクランプした層を足す） |
| 1 つの GPU とキャッシュを分け合う計画（R3b4） | tick の物（Core、`NullBackend` と、`FramesInFlight` を置けて読んだ回数を数える偽のバックエンド。§8.4、Issue #710）: tick の印: 同じバックエンドの 2 つのエンジンに同じ印 S1 を渡して A、B と描くと、tick もキャッシュのフレームも 1 つで、印 S2 の A、B で 1 つずつ進むこと。A、B ｜ B ｜ A、B に印 S1 ｜ S2 ｜ S3 を渡すと、キャッシュのフレームが 1、1 ｜ 2 ｜ 3、3 で、3 つ目の tick の A が前の tick に加わらないこと（印のない同じ呼び方は 1、1 ｜ 2 ｜ 2、3 で、`SharedCacheTests.Frame_PlansDrawnInTurn_MovesOnOnceATick` の ABBABAB のずれがそのまま通ること）。印は等しいかだけを比べること（減る値と 0 を渡しても tick は印の違いで進み、アニメーションの時刻は偽の `TimeProvider` の時刻であること）。同じ印で A を 2 回描くと、tick もキャッシュのフレームも進まず、2 回の送りの和が 4,194,304 B を超えないこと。印のある A が始めた tick に印のない U が加わること（印 M の A、U、印 M の B で tick が 1 つ）。印あり、印なし、印なし、印ありの順（印 M の A、印のない U を 2 回、印 M の B）で tick が 3 つになり、2 回目の U が印のない新しい tick を、B がもう 1 つ新しい tick を始め、どちらも 1 tick の送りの数を 0 に戻し、B が `FramesInFlight` を読み直すこと。印のある呼び出しのないまま、印 M の A の後に同じバックエンドで待つヘッドレスの `Render` を 3 回呼ぶと、どの `Render` も終わり（見張りの時間つき）、2 回目からの `Render` が印のない新しい tick を始めて、1 tick の送りの数を 0 に戻すこと。印のない U と V だけでは、今までどおり U、V、U が tick 1、1、2 になること。M1、M2、M1 の印がどれも新しい tick を始めること。tick の途中で、入ったエンジンを破棄しても、同じ tick のほかのエンジンが加わること。使い手: マウスだけのフレームが tick に入り（印のない見分けで、次の呼び出しが新しい tick を始める）、キャッシュのフレームを進めないこと。仕様のないエンジンが tick に入らないこと（ほかのエンジンの決めが変わらない）。計画のフレーム: 飛ばさない tick で最初に始まった計画のフレームだけがキャッシュのフレームを進め、同じ tick の後の計画は加わること。図のプロットの計画が計画のフレームを始めないこと。走査の中で例外を投げた `Render` の後に、同じバックエンドの別の計画が描けること（計画のフレームが閉じている）。再入: 利用者の `IScale` が走査の中で同じバックエンドの別のエンジンを描くと、内側の `RenderFrame` が `InvalidOperationException` を投げ、`IScale` がそれを捕まえて続けた外側の計画の決めと記録が、内側の呼び出しのない場合と同じであること。別のバックエンドのエンジンなら投げないこと。Release のビルドでも投げること。tick の中の段: 待つヘッドレスの `Render` が 3 回以上回る間、キャッシュのフレームが回の間に進まないこと（`Render` の初めに多くて 1 つ）。その間に描かないほかの計画の値（予算の合計と tick の時間の和）が、3 回目からの回の和にも入り、最初の回に密度に替えた層が後の回で戻らないこと（行 R3b2 の `TickSumTests.WaitingRender_LaterRounds_CountNoOtherPlan` を置き換える）。ほかの計画が今の tick に使ったページとタイルが、どの回の求めでも追い出されないこと。段の初めに、前の段で求められなかった「求めた」読みが取り下げられ、前の段で求められなかった読み終えたページが送らずに空き、キャッシュのフレームの番号が変わらないこと（internal の口で、回の間に求めるページを変える）。予算が満ちたと決めた回の後の回も、常駐していないページの求めに −1 を返し、回が終わること。待つ `Render` の回（Issue #742 の決定 1・6）: 40 ページの待つ `Render` が、8 回でなく 5 回で終わること（`PointPagesTests.HeadlessRender_FortyPages_RoundsOfTenPages` を直す）。断られた求めが一覧の数を超える回でも、先頭の分を求め直し、残りを次の回の記録が求めて、全部のページを送って終わること（1e9 点の場面は試験に大きすぎるので、試験の差し込み口 `RefusalLimit` で一覧を 5 個にし、40 ページの `Render` が 6 回で終わること）。表示の道（`PlotEngine`）のフレームは、断った求めを持っていても求め直さないこと。求め直しを外した変異で 5 回の試験が落ち、表示の道に求め直させた変異で表示の道の試験が落ちること。待つ `Render` の印（Issue #742 の決定 2・3・7。Issue #739）: 予算に入らないページを残して終わる待つ `Render` の後に、`HeadlessRenderer.IsProvisional` が真になること。印を立てない変異で、この試験が落ちること。試験の `MaxRounds` で回数の上限に当てて終わった `Render` でも、`IsProvisional` が真になること（Issue #742 の決定 12）。図の 1 つのプロットだけがページを残して終わると、`Render(FigureSpec)` の後の `IsProvisional` が真になること（`PlotEngine` と同じ OR）。1 tick の送り: 印を渡す 1,280 × 1,280 のエンジン 2 つに 2,048 × 2,048 のラスタを描き、片方が 1 tick 描かずに戻る台本で、どの印の tick の送りも 4,194,304 B を超えず、入らなかったタイルが次の tick に送られて、どちらのエンジンも暫定の印を消すこと。送りの数が tick を始めるときに 0 になり、`Sent` では戻らないこと。倍率: `FrameTick.GpuTimeScale` に 0、負の値、NaN、+∞ を置くと `ArgumentOutOfRangeException` で、値が変わらないこと。同じバックエンドの 2 つのエンジンの tick の和に同じ倍率が掛かること（倍率を掛けない和が 7.14 ms の 2 つの計画が、倍率 2.0 でどちらの決めでも 14.28 ms と見ること）。値を変えると、どちらのエンジンも次の描画で、マウスだけのフレームのために残したプロットを使わずに記録し直して判定し直し、同じ値なら記録しないこと。値を置いてもエンジンが `FrameRequested` を出さないこと。計画が書く最後の値が倍率を含まないこと。予算の合計と替わる層が、倍率 1.0 と 2.0 で同じこと。`HeadlessRenderer` の計画（1 枚の図、図、図の各プロット）がバックエンドの値を読むこと。飛ばすもの（§5.2 の「終わっていないフレーム」、§5.3 の「GPU の先行」、§7.1 の「tick を飛ばす」、§7.2、§7.5。行 R3b2 の Issue #677 の項目を、印を渡す形に直して移した）: バックエンド（D3D11、WARP、組を読めないことにするタイマーの差し込み口）: 組を止めたいちばん外のフレームを 0・1・2・3 個閉じると `FramesInFlight` が 0・1・2・3 で、止めを外すと、待たずに 0 に戻り、時間が番号の順に届くこと。口を呼ばずに開いて閉じたいちばん外のフレームが、`FramesInFlight` を増やさず、`LastFrameTime` を変えず、組を使わないこと（次のフレームが同じ組を使う）。外のフレームの中で、最初の口を呼ぶまで組が始まらず、時間が 0 より大きいこと。WPF の形（外のフレームの中で `Draw` と `D3D11SharedSurface.Present`、`Flush` が 2 回）のフレームが 1 と数えられること。128 組を止めて輪を埋めると 128 を返し、そのあと組なしで閉じたフレームを数えないこと。喪失を投げた後と破棄の後に 0 を返すこと。`FramesInFlight` を読むことが確保しないこと。数える読みの喪失（`FramesInFlight_DeviceRemovedWhileSkipping_ThrowsAndNextFrameDraws`）: 組を止めて数を 2 にしたまま、`GetDeviceRemovedReason` の差し込み口に喪失の理由を返させると、`FramesInFlight` が `GpuDeviceLostException` を投げ、バックエンドが喪失の状態になること。印を渡したエンジンの `RenderFrame` が同じ例外を投げ、tick の決めを置かないこと（同じ印で次に入るエンジンが数を読み直す）。次の `RenderFrame` が 0 を読んで飛ばずに描き、`BeginFrame` がデバイスを作り直すこと。外のフレームを持たないエンジンが、喪失の後に飛び続けないこと。数が 0 なら `GetDeviceRemovedReason` を呼ばないこと。`GetData` の差し込み口に喪失の HRESULT を返させても、同じく投げること。問い合わせの作成の差し込み口に失敗を返させると、デバイスの作成が `InvalidOperationException` を投げ、欠けた輪を残さないこと。エンジン（Core、`NullBackend` の `FramesInFlight` を置ける形）: 印を渡すと、1 では描き（記録の回数が 1 増え、`LastFrameSkipped` が偽）、2 では飛ばす（記録の回数も、バックエンドの `Draw` とフレームの数も変わらず、`LastFrameSkipped` が真、`IsProvisional` が変わらず `ProvisionalChanged` が出ず、`FrameRequested` が 1 回出る）こと。印を渡さないと、2 でも描き、`LastFrameSkipped` が偽で、`FramesInFlight` を 1 度も読まないこと。暫定のフレームの後に飛ばした tick も、暫定の印を変えないこと。飛ばした tick に置いたビューと仕様を、数が 1 に戻った次の印の tick が描くこと。飛ばした tick にアニメーションが進まず、次に描く tick がその時刻（偽の `TimeProvider`）のビューを描くこと。飛ばした tick がキャッシュのフレームを進めず、描いた tick に求めた読みが取り下げられないこと（1 tick おきに飛ぶ台本で、ページが届いて暫定の印が消えること）。同じバックエンドのエンジン: 同じ印の A、B の tick で、A のフレームが数を 1 から 2 にしても（偽のバックエンドは、閉じたフレームで数を 1 足す）、B が A の決めに従って描き、その tick に `FramesInFlight` を読むのが 1 回であること。数が 2 の tick に A も B も飛び、1 に戻った次の印の tick に A も B も描くこと。B、A の順でも同じこと。遅れたエンジン: 印 S1 で A と B が飛び、印 S2 で B だけが呼ばれて飛び、数が 1 に戻った印 S3 の tick に A が最初に呼ばれると、A が数を読み直して描くこと（PR #705 のレビューの問い 1）。まだ描いていないエンジン: 印 S1 の tick を数 2 で飛ぶと決めた後に、同じ印で入る新しいエンジンが最初のフレームを描き、決めを変えないこと（同じ tick の後のエンジンは飛ぶ。PR #705 のオーナーの決定、2026-12-05）。GPU が 1 tick に 1 フレームだけ終える偽のバックエンドで、印を渡して 600 tick 回し、A と B の飛ばした tick の数が同じであること。入力の台本: 数を 2 に置いたバックエンドで `InputScript` の台本を再生すると、どの段も描き（`LastFrameSkipped` が一度も真にならず）、台本が終わり、最後の画素が、数 0 で再生した画素と同じであること（WARP、不変条件 11、PR #705 のレビューの問い 2）。ヘッドレス: 数が 2 以上でも `HeadlessRenderer.Render`（待つ `Render` を含む）が描くこと。WPF（`tests/HyperPlot.Wpf.Tests`、D3DImage の道）: 同じ `Dispatcher` の 2 つのビューが、`CompositionTarget.Rendering` の 1 回の呼び出しで同じ印を渡して 1 つの tick に入り、`FramesInFlight` を 1 回だけ読むこと。組を止めて数を 2 にした tick の `Render` が、写しを送らず、描いたフレームの数を増やさず、つないだままで、止めを外した次の `Render` が描いて写すこと。描いた tick が `FramesInFlight` を 1 だけ増やすこと。読み出しの道も同じこと。ビューの `GpuTimeScale` がバックエンドの値を読み書きし、1 つのビューで置いた値をもう 1 つのビューが読むこと、例外がバックエンドと同じこと、置いたビューだけがフレームを求めること、破棄したビューに置いても何もしないこと。ベンチの場面 `lead`（行 R3b4 の実装、Issue #710 の 2026-12-05 の 3 回目の決定 2）: tick の間に約 1 ms ごとにタイマーを読む `Poll` をやめ、終わっていないフレームの数は製品の道（tick の初めの 1 回）だけが読むこと。場面の読みのない形で、0.3 ms を超える `GetData` が出ないことを記録に書くこと（Issue #704 の Result の条件で）。WPF の印（Issue #747 の 2026-12-05 の決定。`tests/HyperPlot.Wpf.Tests`、`OsTiming`）: 実際の `Rendering` を 300 回回すと、どの回もビューが前の回と違う印を渡し、ビューが描いた回はどれも前の回と違う tick に入ること。同じ `Dispatcher` の 2 つのビューが、実際の 1 回の `Rendering` で同じ印を渡して 1 つの tick に入ること。すべてのビューが外れた後に別のビューがつないでも、ホストの資源のハンドラーがそのビューより先に呼ばれ、同じ回のビューが同じ印を渡すこと。`RenderingTime` を記録し、直前と同じ値の数と、イベントの間の DWM の更新の数を出力に書くこと（CI の windows-latest では 600 回で 0 回。差はどれも 15.625 ms の整数倍だった）。Zero-Alloc: 1 つと 2 つのエンジンで、印のある tick の入り、飛ばす tick と描く tick が交互に来る台本、計画のフレームの始まりと終わり、待つ `Render` の段、断られた読みの求め直し（Issue #742 の決定 1）、倍率の読みが、温まった後に確保しないこと（WPF のない STA のスレッドのビューの台本も）。今のテストへの影響: Core の偽のバックエンド（`NullBackend` ほか、テストの `IGpuBackend` の実装）は 0 を返すので、期待は動かない。WARP でエンジンを回すテスト（`DensityRenderTests`・`InteractionRenderTests`・`SelectionRenderTests`）は印を渡さないので飛ばず、期待は動かない。WPF のテストはビューが印を渡すので、`ReadPixels` を挟まずに 3 回以上続けて回す tick が、WARP が遅れると飛びうる。条件が成り立つまで回すループは、飛ばした tick が求めを残し、条件を変えないので、そのまま通る。WPF の tick を回して描いたフレームの数の増えを見る所（`HyperPlotViewTests` の `FramesDrawn` を読む所）は、飛ぶと前のフレームを読むので、差し込み口で数を 0 に置くか、描いた tick だけを数える形に直す。実際のデバイスでエンジンのフレームの確保を数える Zero-Alloc のテストは、印を渡さずに数えるので、数えたフレームはどれも描いたフレームである |
| GPU のクロックを追う比（R3b5） | 比（Core、GPU 時間を置ける偽のバックエンドと tick の物。§5.5.2 の「クロックを追う比」、Issue #766・#777）: 生の点で描く `Auto` の層があるフレームの比が、そのフレームの GPU 時間 ÷ 見積もり（固定の項 1.56 ms を含み、利用者の倍率も比も掛けない値）になること（internal で読める直近 2 フレームの比で見る）。時間が何フレームか後に届いても、同じ番号のフレームの見積もりと組になること。2 フレームの小さいほうで上げる（決定 25）: 比 1 で、比 3 のフレームの後に比 1 のフレームが届いても、比は 1 のままであること（1 フレームの跳ねでは上がらない）。比 3 と比 2.5 のフレームが続けて届くと、1 つ目では 1 のままで、2 つ目が届いたところで 2.5 になること。比に入れたフレームが 1 つしかない間（初めのフレームと、デバイスを失った後）は、比 3 のフレームが届いても上がらないこと。比に入れないフレーム（見積もりが下限より小さいフレーム、試す時間の間のフレーム、生の点を描く層がないフレーム）が 2 つの間に挟まっても、その前後の 2 フレームで上がること。偽の `TimeProvider` で、比 3 のフレームの 1.5 s より後に届いた比 3 のフレームでは上がらず（古いほうを捨てる）、その次の比 3 のフレームで上がること。1.5 s ちょうどの間なら上がること。組の幅を試す時間と別に置けること（試験が組の幅だけを 0.5 s にすると、0.6 s 離れた 2 つ目では上がらないこと）。試しの後の最初のフレーム（決定 32〜34）: 比 3 のフレームの後、外れの後の層が密度で 3 s（次に試すまでの間）、試す時間で 1.5 s を過ごし、試しの後の最初のフレームが比 3 なら、その 1 フレームで比が上がること（組の幅を見ない）。続く 2 つ目のフレームからは組の幅で見ること（印は 1 フレームで下りる）。試しをはさまない密度の間（点の数の条件で 2 s）が組の幅より長ければ、その後の比 3 のフレームでは上がらないこと。2 つの層の試しが重なっても（1 つ目の層の試しの途中で 2 つ目の層が試しに入る）、両方が終わった後の最初の比 3 のフレームで上がること。試しが当たって試しの後の最初のフレームの比が 1 なら、試しの前の比 3 のフレームと組になっても比は上がらないこと（小さいほうが 1。決定 37）。試す時間の途中で層が密度に替わって試しが切れたときは印が立たず、その後の比 3 のフレームは組の幅で見ること（決定 36）。デバイスを失うと、環と 2 フレームの比とともに「試しが終わった」印も下りること（決定 37）。印を渡す 2 つのエンジンのフレームが 1 つずつ届くと、エンジンをまたいだ 2 フレームの小さいほうで上がること。2 フレームの比の小さいほうが今の比（戻した値）より小さければ、比は変わらないこと。比は時間とともに 1 に向かって下がり、1 を下回らないこと。戻す式（決定 20）: 偽の `TimeProvider` で、比 4 から $h$ 進めると 2（比 − 1 を半分にする形の 2.5 ではない）、$2h$ 進めると 1 ちょうどになり、さらに進めても 1 のままであること。比を取るフレームのない間（層が密度で描く間）も下がること。見積もりが下限より小さいフレーム、生の点を描く層がないフレーム（`Density` の層だけのフレーム、`Auto` の層が全部密度で `Points` の層も polar の層もないフレーム。行 R3e2 までは `Points` の層だけのフレームも入っていた。Issue #806 の決定 5）、時間の届かないフレーム（時計が飛んだフレーム、デバイスの喪失を見たフレーム）からは比を取らないこと。行 R3e2 までは、生の点の `Auto` の層と `Points` の層を描くフレームと、1 つのいちばん外のフレームのほかの計画が `Points` の層を描くフレームからは比を取らず、`Auto` の層だけのフレームからは取ること（Issue #759 の決定 39。行 R3e2 が、`Points` の層の予測時間を見積もりに足す形に置き換える。Issue #806 の決定 5）。掛ける所: 比を 2 にすると、層の切り替え、戻りの $\hat{T}$ と $\hat{T}_4$ の条件、パネルの時間の和、tick の時間の和が、利用者の `GpuTimeScale` を 2 にしたときと同じ決めになること。利用者の値 2 と比 2 では、利用者の値 4 と同じ決めになること。点の数の上限と予算の条件は比で変わらないこと。`DensitySwitch.LastTime` と `PointBudget.LastTickTime` が積を掛けた値であること。印を渡す `RenderFrame` のフレームだけが比を育てて掛けること（決定 10）: 同じバックエンドで、印のない `RenderFrame` と `HeadlessRenderer`（待つ `Render` を含む）は、比が 2 のときも比 1 の決めになり、そのフレームの時間が届いても比が変わらないこと。印を渡す 2 つのエンジンが同じ比を読むこと。記録し直す条件（決定 11）: 比だけを変えたフレームは記録し直さず、マウスだけのフレームのために残したプロットを使い、利用者の値を変えたフレームは記録し直すこと。比で描き方が変わったフレームは記録し直すこと。組と環（決定 12）: 計画が置いた見積もりが、いちばん外のフレームを閉じるときの番号と組になること（記録の後にフレームを開く順でも）。1 回の読みで 2 つのフレームの時間が届いても、両方から比を取ること。届いた番号より古い組が捨てられること。129 フレーム続けて時間が届かなくても確保せず、環が 128 組を超えないこと。デバイスを失うと環が空になり、比は残ること。時計（決定 13）: 偽の `TimeProvider` の時刻を進めると、次に読む比が戻った値になり、時刻を進めるだけではフレームを求めないこと。1 つの外のフレームの 2 つの計画（決定 14）: 見積もりが 2 つの計画の項の和に 1.56 ms を 1 回足した値になること。同じ計画の 2 回の決め（決定 21）: 1 つのいちばん外のフレームの中で同じ計画が 2 回決めると、見積もりはその計画の最後の決めの項に 1.56 ms を足した値になり（1 回目の項は入らない）、2 つの計画が入るときは、それぞれの最後の決めの項の和になること。試しに戻す（決定 18。試す時間と間の上限は、試験が internal の口で置く）: 戻りの条件で生の点に戻った層は、試す時間の間のフレームの時間が届いても比が変わらず（同じフレームのほかの生の点の層の分も、同じいちばん外のフレームのほかの計画の分も入らない）、試す時間の後のフレームからは比を取ること。比が 1 まで下がってから戻った層も試す時間に入ること。試す時間の後、試す時間と同じ長さのうちに比が上がって時間の条件で密度に替わると、次に試すまでの間は戻りの条件が成り立っても密度のままで、間の後に戻ると次の試す時間に入ること。外れが続くと、間が試す時間の 1 倍、2 倍、4 倍と延び、上限で止まること。当たり（試す時間の後、同じ長さの間、生の点のまま）で間が最初の長さに戻ること。試す時間の間に替わったときと、点の数の上限か予算の条件で密度に替わったときは、間が変わらないこと。試す時間と間は偽の `TimeProvider` の時刻で終わり、終わってもフレームを求めないこと。ある計画が試す間も、同じバックエンドのほかの計画の生の点のフレームからは比を取ること。印のない `RenderFrame` と `HeadlessRenderer` は試す時間に入らず、間を見ないこと（決定 10）。値（決定 27）: tick の物の internal の既定値が、比を取る下限 4 ms、$h$ 1 s、試す時間 1.5 s、間の上限 8 s、組の幅 1.5 s であること（見積もり 3.9 ms のフレームからは比を取らず、4 ms のフレームからは取る。比 2 から偽の `TimeProvider` を 1 s 進めると 1 になる。試す時間は 1.5 s で終わる。外れが続くと間が 1.5 s、3 s、6 s、8 s で止まる）。密度に替わった理由（決定 23。印のない使い手と `HeadlessRenderer` でも同じ）: 時間の条件（層の $\hat{T}$、パネルの時間の和、tick の時間の和）で密度に替わった層は「時間」を、点の数の和か予算の条件で替わった層は「点の数か予算」を覚えること。仕様を変えると理由を捨て、利用者の `GpuTimeScale` を変えても残ること。外れの後の間にある層は、仕様を変えると間も捨て、そのフレームで、覚えた描き方のない層として生の点で描き、試す時間には入らないこと（決定 38）。`DensityThreshold` 1e7 で、「時間」の層は、戻す層を生の点にしたときのパネルの点の数の和が 1e7 ちょうどで、時間の 2 つの条件が成り立てば戻り、1e7 + 1 では戻らないこと。「点の数か予算」の層は、和が 9e6 では時間の条件が成り立っても戻らず、8e6 を下回ると戻ること。理由によらず、時間の 2 つの条件と予算の戻りの条件が成り立たなければ戻らないこと。上限の際（決定 23）: 「時間」の層（点の数の和 9.9e6）が、比が下がって戻った後、和が 9.9e6 のまま 300 フレーム描くと、生の点のまま替わらないこと。続けて和を 1.01e7 と 9.9e6 に 1 フレームずつ交互にすると、最初の 1.01e7 のフレームで点の数の条件で密度に替わって理由が「点の数か予算」になり、その後の 9.9e6 のフレームでは戻らず、交互にする間ずっと密度のままであること（入れ替わりは、戻りの 1 回と点の数で替わる 1 回の 2 回だけ）。決めのないフレーム: 飛ばした tick とマウスだけのフレームからは比を取らないこと。読める値（決定 16）: internal の比が読めること。確保: 比を追う段が、温まったフレームで確保しないこと（Zero-Alloc） |
| 散布のヒットテストと選択（R3c） | 索引の問い合わせ（Core）: 範囲を索引が求めた軸で、範囲と重ならない矩形の `Count` が `Inside` 0・`Touching` 0、`GetCells` が 0 であること（x だけ・y だけが外れる矩形、範囲の端にちょうど接する矩形、hi = lo の軸）。範囲と重なる矩形では、切る前と切った後の数が総当たりの数を同じく挟むこと。範囲を引数で渡した軸では、今のまま端の目の点を数えること。空のスナップショットが `Inside` 0・`Touching` n のままであること。切り替え（行 R3b1 の試験）: データの範囲の外の画面で、`Auto` の層が生の点になること。`SeriesHit.Count`: 行を指すヒットが 1（系列・要素・image・散布の点）。索引の道のヒットテスト（Core、偽のバックエンド）: 生の点の距離とホバーの印の画素が、頂点シェーダと同じ量子化を CPU で行った画素から求めたもので、目盛りに寄って描かれる場面（§5.5.2 の「限界」の、小さな塊を拡大した画面）で、倍精度で写した位置ではなく描いた位置に印が付き、x と y が倍精度の真の値であること。同じ距離（3.0・3.4・3.8 画素のように、2 つずつの比べでは推移しない候補を含む）: 131,073 行の層（索引の道）の答えの距離が、総当たりの最も近い距離から 0.5 画素以内で、同じスナップショットと同じカーソルに同じ点を返すこと（決定 21。対角が 0.5 画素以下のセルの代表の点が答える場面を含む。元の行の小さい方とは比べない）。131,072 行の層（CPU の道）が行の小さい方を答えること（決定 16。行 R3a の行の項目）。探し方（`SpatialSnapshot.Nearest`、Core）: 一様、入れ子の塊、同じ位置に `LeafCapacity` を超える点のデータで、`XY` と `X` のモード、x と y の拡大の度合いが違う画面について、答えの距離が総当たりの最も近い距離から 0.5 画素以内であること（上限で止まった葉は先頭の `LeafCapacity` 点の総当たりと比べる）。半径の中に点がなければ答えないこと。d + 0.5 画素を超えるセルを降りないこと（internal の数え口）。`SizeBy` の層で、印の半径が最大の点に、半径にその印の半径を足した距離まで答えること。待ち行列を小さくした試験（internal の口）で、あふれたらあふれたセルを読まず、それまでの最良の点を暫定の印つきで返すこと。時間は §9 の要件 P-5 の計測で測る。密度で描いている層が、選んだ水準のタイルのビン・祖先のタイルのビン・葉の塗りのそれぞれで、描画と同じビンの、正規化する前の点の数と中心を返し、`Row` が −1 であること（総当たりの数と一致）。点の数が 0 のビンで答えないこと。切り替えの帯の中で、最後に描いた描き方で答えること（帯の中で生の点から入った場面と密度から入った場面）。粗いスナップショットの間は `CoarseDensity` のビンの数を暫定の印つきで、作り直しの間は前の `Full` で暫定の印つきで答えること（`TestStorage` で構築を止める）。ホバー: 密度のヒットの印がビンの枠であること（`RenderList`）、ツールチップの既定の中身に「n = 点の数」があること。選択（Core）: point の層の `SelectedRowsAsync` が、CPU の道（ワーカーのビット列）と索引の道（索引から引く）の両方で、矩形・X の範囲・投げ縄の総当たりと同じ行を返すこと（境界の目にかかる点、セルが多角形の内・外・またぎの場合、分けた層とファセットの元の行）。強調（`RenderList`）: 選択を変えたフレームが残す層を描き直し、選択を変えないマウスだけのフレームが写すだけであること（選択の版）。生の点の述語の定数（矩形と X の範囲の 4 つ）と投げ縄のマスク、はさみ切りをしないこと。密度の強調が述語の領域の切り抜きで、ワーカーの仕事を積まないこと。葉の塗りの投げ縄の切り抜き（Issue #576）: マスクの原点が (7, 5) で幅が 0〜33・64・70 画素、原点が (0, 0) と負の (−37, −3) で幅が 0・1・2・17・31・32・33・70 画素で、ビットが凹の多角形・マスクの端で切れる多角形・1 画素おき・全部・なし・乱数のとき、マスクの中・端をまたぐ・外・1 画素の中の矩形のどれでも、マスクの箱の画素ごとに、記録した矩形の面積が、画素の中心を `RenderList.Holds` で判定した色の側に矩形のその画素の分だけあり、1 つの画素に触れる矩形が 1 つで、矩形の数が行ごとの連続の数であること。箱の外には記録しないこと。int にも float の整数にも収まらない大きさの矩形が、マスクの箱を切ったときと同じ矩形になること。切り抜きがマスクの箱の外へ 1 画素でも出ると例外を投げ、箱の中の切り抜きでは記録すること。投げ縄のマスクのビット（Issue #591）: 行の連続のビットを語の単位で立てた結果が、5 語の行のすべての始めと終わりの列の組で、1 ビットずつ立てた結果と同じで、先に立っていたビットが残ること。エンジンを通して、行の連続が語の中の列 31・0・1 で始まり、列 30・31・0 で終わり、1 語・2 語・3 語以上にまたがる投げ縄で、パネルの画素ごとの領域の判定が偶奇の規則と同じであること。エンジンを通して、葉の塗りの密度に凹の投げ縄・パネルの端で切れる投げ縄を置き、全体表示と、セルがパネルの外へ出る拡大した表示で、パネルの画素ごとに、中心を含む矩形が 1 つで、その不透明度が領域の中は塗りのまま、外は 0.2 倍であること。密度のクリックが、そのビンの範囲の矩形の選択になること（拡大の度合いで範囲が変わること）。WARP（D3D11）: 頂点シェーダの述語の判定が、CPU で同じ量子化（描いた位置）とマスク（投げ縄は画素の単位）で点の中心を判定した結果と同じ点を選び、選ばない点の不透明度が 0.2 倍であること。ゴールデン画像: §10.1 の (55) と (56)。`SelectedRowsAsync`: 索引ができる前は `Full` まで待って正確な行を返し（`TestStorage` で構築を止め、`ValueTask` が終わっていないこと、構築を放した後に総当たりと同じ行）、作り直しの途中は待たずに前の `Full` の行を返すこと。ヒットテスト: 常駐していない点にも答え、そのフレームが暫定なら暫定の印が立つこと。密度のビンと別の層の点が同時に当たると、点のヒットが先で、ツールチップに両方が並ぶこと。パネルの中に描いた点だけに答えること（Issue #569。CPU の道の 131,072 行の層と、索引の道の 131,073 行の層の両方で、同じ点の集まりに同じ答え）: `X` のモードで、カーソルの x から半径の中にあり、y がビューの外の点には答えず、同じ x でビューの中にある点に答えること。ビューの中に点がなければ答えないこと。`XY` のモードで、カーソルがパネルの辺から半径の中にあるとき、辺の外に中心のある点（印がパネルにかかるものを含む）に答えず、辺の上に中心のある点に答えること。`Clamp` の軸で、ビューの外の値の点（辺の上に描く）に答えること。flip のパネルで、同じ規則が画面の縦と横を入れ替えて成り立つこと。ビューを動かして点がパネルに入ったフレームから答えること。索引の道の探しが、ビューにかからないセルを降りないこと（internal の数え口で、`X` のモードの読んだ点が、カーソルの帯にかかりビューにかかる葉の点の数を超えないこと。点が疎な拡大の場面で、y の範囲の全体の葉を読まないこと）。答えの距離が、パネルの中に描いた点だけの総当たりの最も近い距離から 0.5 画素以内であること（一様、入れ子の塊、x と y の拡大の度合いが違う画面）。系列と棒の `X` が変わらないこと（y がビューの外の行にも答える）。選択の行の集合が変わらないこと（X の範囲が、y がビューの外の行も選ぶ）。間引いている `Points` の層（行 R3b2 の 6 本目、Issue #674）: ブロックの先頭に入らない点に答えず、先頭の点に答えること（段 1/2 と 1/64。答えの点が、ページの歩みで印を付けた描く点のどれかで、描く点の中で最も近い距離から 0.5 画素以内であり、描かない点のほうが近いカーソルでもその点に答えないこと）。写しの位置ごとの描くかどうか（104,729 の逆数で求めたもの）が、段のページが持つ点（ページの歩み）と、どの位置でも一致すること（ブロック 32,768 点と 512 点、段 1・3・9、最後の短いブロックを含む）。不ぞろいな部分の層（行 R3b3。行の 9 割と 2 % ずつの 6 部分）で、間引いた `Points` の層の描くかどうかが、部分ごとのブロックの点の数（32,768 と 1,024）で求めたものになり、段のページが持つ点と、どの部分のどの位置でも一致すること（段 1/2 と 1/64）。どの段（1〜1/512）でも、ブロックの点の数 512・1,024・32,768 の部分の満ちたブロックが、ちょうど s × ブロックの点の数の点を持つこと。順番の計算が、ブロックの並びを作る式の逆になっていること（満ちたブロックと最後のブロックの全部の位置で、並べ替えた後の番号と一致）。送り直しの途中のブロックの、求める段の先頭の点に、暫定の印つきで答えること。満ちたブロックを含まない 0.5 画素以下のセルを、代表の点で答えないこと。Zero-Alloc: 索引の道のホバー（生の点と密度）、強調したマウスだけのフレーム |Zero-Alloc: 索引の道のホバー（生の点と密度）、強調したマウスだけのフレーム、投げ縄の選択を替えるフレームと投げ縄を置いたままビューを替えるフレーム（CPU の道と索引の道の生の点、タイルの密度、葉の塗りの密度。試験は JIT で走るので、NativeAOT だけで起きる確保は §9 の `selection` の場面で数える。Issue #570） |
| 選択のない常駐の印（R3c2） | 描画（D3D11、WARP）: 強調のない run が深度を読まないピクセルシェーダで描かれ、強調のある run が深度に載せた割合を掛けるシェーダで描かれること（記録の並びに両方の run を交互に置き、run ごとに選ばれること）。強調のない run の画素が、直す前と同じであること。行 R3c の `ResidentMarkers_FadeOutsideTheRegion_AsTheCpuJudges`（矩形と投げ縄）と、`points-selection.png` の比べが変わらずに通ること。計測（NativeAOT）: 上の「強調のない run の描き方」の場面を、直す前と後で交互に |
| カテゴリの x の line・step・point（R3e1） | ワーカー（Core）: 系列とカテゴリのセルごとの最初・最後・最小・最大の行が、行を番号の順（同じ番号は行の順）に安定に並べ替えた総当たりの基準と一致する（番号が混ざる行、1 つのカテゴリに 1 行と多くの行、番号 −1 と NaN の y を含む）。部分の数を 1・2・3・8 にした仕事の結果がどれも同じで基準と一致し（最初と最後の行と、同じ値の最小と最大が部分の境をまたぐ場面と、チャンクを取れずに部分を作らない仕事を含む）、セルの並びの始まりが 64 B に揃う（Issue #798 の決定 1・7）。縦の rule の行の数（Core）: 部分の数を 1・2・3・8 にした数え方が、列を作った名前を行の区間で数えた基準と一致する（区間がチャンクの中で始まり、チャンクの中で終わる場面と、名前が null の行を含む。Issue #798 の決定 12）。15 ワーカーのプールで、279,620 カテゴリ（部分の和 33,554,400 B）は部分の形で、279,621 カテゴリ（33,554,520 B）は共有の形で数え、どちらも名前を数えた基準と一致する（決定 15・16）。記録（Core）: 線の点がセルの数 × 4 以下で、行の数によらない。カテゴリの数が画素より多いとき、画素列ごとにまとめた 4 点が総当たりと一致する。point の点が `BandX(i) + BandWidth / 2` に記録され、既定の余白では (i + 0.5) · W / n と一致する。カテゴリの y の point が `ArgumentException` のままで、flip のカテゴリの x の point が縦に並ぶ。最初か最後の y が NaN のカテゴリと、行がどれも NaN のカテゴリで線が切れ、行のないカテゴリでは切れない。step が切れ目をまたいで曲がらない。ビューのすぐ外の行のあるカテゴリが 1 つずつ描かれる。画素列ごとにまとめた 4 点の x が画素列の中央（+0.5）にある（Issue #800 の決定 4）。コンパイル（Core）: カテゴリの x の line・step の stat と、色で分けた line・step の nk × nx > 2^24 が `ArgumentException`（決定 4）。ビルダ（Core）: `Line`・`Step`・`Point` の `CategoryRef` 版が、仕様の層と同じものを作り、`Bar(CategoryRef, …)` と同じ列の検査をする（決定 1）。ヒットテスト（Core）: カテゴリの x の line・step の `X` と `XY` が、描いた点（カテゴリごとの 4 点、画素より多いカテゴリでは画素列ごとの 4 点）の総当たりの最も近い点と同じ行を返し（まとめた 4 点では、その点の行: 列の最初のセルの最初の行、最後のセルの最後の行、最小と最大の y の行）、NaN の行と step の曲がり角に答えない（決定 3）。索引の道（Core）: 131,072 行を超えるカテゴリの x の point が索引の道で描かれ、点の画素が band の真ん中と一致し（既定の余白と逆向きの band）、番号 −1 の行を描かず、ヒットテストの x が番号である（決定 2）。カテゴリが 2^24 を超える列を x に持つ 131,072 行を超える point が `ArgumentException` で、2^24 ちょうどの列は通る（決定 5）。行が `Array.MaxLength` を超えるカテゴリの x の point も `ArgumentException` で、`Array.MaxLength` ちょうどは通る（PR #827 のレビュー）。計測（Core）: x の範囲の統計が、カテゴリの x の line と step を出さず、同じ表の数の x の line を出す（決定 6） |
| 索引の道の polar（R3e2） | 検査（Core）: polar の point の層が 131,073 行と 1e7 行で通り、1e7 + 1 行で層の番号と数と上限と要件 G-7 を書いた `InvalidOperationException`。`Draw` が `Auto`・`Density`・`Points` のどれでも生の点を記録し、密度を記録しない。`HitTest` と `Select` が polar のパネルで 0 件のまま。角度の表（Core）: L 個の項が、θ_k = σ · (`Start` + 2πk / L) の sin と cos を倍精度で求めて `float32` にした値と一致し、`Start`・`Clockwise`・R が変わると作り直される。セルの表（Core）: 一周を超える角度（−2〜3 周と約 100 周先）のデータで、角度の軸の基準の画素が [0, L) にあり、倍精度で回してから `float32` にした値と一致する。角度の画素が [0, L) の外にあるセルも描くセルに入り、−2〜3 周の点が CPU の道と同じ数だけ記録される。セルの周（Core、Issue #806 の決定 9）: 角度の軸のセルごとに、一周の目盛りの数 U = L ÷ |倍率|（倍率は倍精度の値で、セルの表の `float32` の倍率ではない）の整数の部分 ⌊U⌋ と小数の部分 U − ⌊U⌋（1e-6 以内）を持つ。1,000 周のデータでは、どのセルも一周より広く整数の部分が 0 より大きく、半周のデータと値を留める角度の軸では、どのセルも 0 である。WARP（D3D11）: 131,073 点の polar の層（theta = x と theta = y、`InnerRadius` 0 と 0.3、`Clockwise` の真と偽）の画像が WARP のゴールデン画像と一致し（ハードウェアの画像とは比べない）、2 つのプロセスで描いた画像がバイト単位で同じ。ストリーム出力で読んだ頂点シェーダの中心と `PolarTransform.Map` の位置のずれの最大が、試作の場面（R = 540 と 4,000）で、試作の Rotate の WARP の値（3.0e-4 px と 2.3e-3 px）以下で、角度が −2〜3 周、1,000 周、1e5 周にわたる点（索引のセルが何周にもわたる）でも 1.6e-7 × L px（R = 540 で 5.4e-4 px、R = 4,000 で 4.0e-3 px）以下（Issue #806 の決定 9。§5.5.2 の「セルの中の周」で測った最大の約 1.1 倍。周を引かない形は 1,000 周で 0.11 / 0.85 px になり、超える）。c < 0 の点（穴の中と半径が負になる所）を描かず、c = 0 の内側の縁で CPU の道と描く点が一致する（c = 0 の点は、セルの目盛りへの切り捨てで 0 の下に読まれても描く。§5.5.2 の「範囲の端」）。c > R − r0 + 0.25 の点は、切れ目から c の `float32` の丸めの幅（R = 540 で 3.1e-5 px、R = 4,000 で 1.14e-4 px）より外のものを描かない。角度が一周を超える点は一周に回って描かれる。角度の表の持ち主（D3D11）: 同じ (L, `Start`, σ) の 2 つのパネルが 1 つの表を使い、違う R の 2 つのパネル（free の theta のファセット）は 2 つの表を使う。フレームで使っていない表がある間は、新しい組がその表を作り直して並びを伸ばさない。同じビューを描き直すフレームは表を作らず 0 B で、デバイスの喪失の後に作り直して同じ画像を描く。留める角度の軸（Core と WARP）: `Clamp` の角度の軸では基準の画素を回さず、定義域の外（一周を超える所を含む）の点が、CPU の道と同じく定義域の端の角度に描かれる。予算の役（Core、偽のバックエンド）: polar の層の役が `Draw` の 3 つのどれでも `Counted` で、密度に替わらず、パネルの点の数の和と tick の時間の和に入らない。小さい予算で f の段が polar の層にも当たる。時間の段（Core。点の数と ρ を試験で置く口は、行 R3b2 の `SetSums` と同じ形）: n = 1、直径 6 物理画素、ρ = 100 で $\hat{T}_1$ = 18.391 ms、$\hat{T}_{1/2}$ = 8.763 ms なので段 1/2 になり、同じ値のままでは段 1 に戻らない（$\hat{T}_1$ が 11.28 ms 以上）。上の段の予測時間が 11.28 ms を下回っても、最大のビンを 4 倍にした予測時間が 14.1 ms 以上なら上げない。1/512 でも境目を下回らない倍率では 1/512 で描く。最初のフレームと `Draw` が替わったフレームは境目の下の最も大きい段から始める。描く段が時間の段と f の段の小さいほうで、`PointFraction` にその段が出る。`Points` の polar の層は、同じ値でも時間の段で間引かない。`GpuTimeScale` を 2 にすると、同じ値でより小さい段になる。ρ（Core）: R = 540（L = 3,393）、r0 = 0 で、Δa = 10・c が [0, 10] のセルの扇は 0.926 物理画素なので 1 物理画素で割り、[100, 110] のセルは 19.444 物理画素で割る。Δa が L を超えるセルは一周の面積（c が [0, 540] で 916,088.4 物理画素）。半径の範囲が切るセルは、セルと同じ幅の帯を範囲の中に置いて、その面積で割る（決定 14）。中心に 1 画素だけかかる c が [−99, 1]・1,000 点のセルは、範囲の中の [0, 100] の同じセルと同じ ρ（1,000 ÷ 92.59 ≈ 10.8。切った 0.009 物理画素の扇で割れば 1,000）になる。外側の縁に 1 画素だけかかる c が [539, 649]・1,100 点のセルは、[430, 540] の同じセルと同じ ρ（約 1.11）になる。c が [−100, 1,000] で範囲より広いセルは、1,000 点を、範囲に切らない [0, 1,100] の扇で割る（決定 15）。R = 100（L = 629）で c が [−20, 130]・30,000 点の一周のセルは、30,000 ÷ (π × 150²) ≈ 0.424 になる。拡大の台本には範囲より広いセルがないので、決定 15 は台本ではなく、この単体の検査の例で示す。同じ密さの点が範囲の外に続いても、範囲の中で止まる点と ρ が 1.5 倍より大きく違わない。追う比の見積もり（Core、GPU 時間を置ける偽のバックエンドと tick の物。Issue #806 の決定 5）: 生の点の `Auto` の層と、cartesian の `Points` の層（段 1）と、polar の層（時間の段 1/2）を 1 つのフレームに描くと、見積もりが 1.56 ms と `Auto` の層の項と、`Points` の層の段 1 の項と、polar の層の段 1/2 の項（点の数と ρ を半分にした値）の和になり、tick の時間の和には 1.56 ms と `Auto` の層の項だけが入る。予算の小さいフレームで `Points` の層と polar の層を f の段 1/2 で描くと、見積もりに 2 つの層の段 1/2 の項が入る。予算の合計は `Counted` の層の要るバイトを全部数えるので、f が 1 を下回ると `Auto` の層はどれも密度になり、生の点の `Auto` の層と段 1/2 の `Points` の層を 1 つのフレームに描くことはない。そのため、2 つの場面に分けて確かめる。点を描かない段の `Points` の層の項は 0。polar の層だけのフレームと、`Points` の層だけのフレームの比が、GPU 時間 ÷ 見積もりになり、比が上がって polar の層の時間の段が下がる。`Density` の層だけのフレームと `Auto` の層が全部密度のフレームからは、今のとおり比を取らない |
| 線分ごとの色（R3e4） | 検査（Core）: 数の `ColorBy` を持つ rule・segment・errorbar が通り、M4 の線の Geom（line・step・area・band）の数の `ColorBy` が `ArgumentException` のまま。見える要素が 4W を超える rule と errorbar が画素列ごとにまとめず要素ごとに記録され、見える要素が 131,073 で「行 R3e3」を書いた `InvalidOperationException`（行 R3e3 まで）、segment の 131,073 要素も同じ。記録（Core）: errorbar の 1 要素の縦線と端 2 本が同じ色。色の値が NaN の要素を記録せず、数の色の errorbar の `HitTest` がその要素に答えない。WARP（D3D11）: rule・segment・errorbar の色の違う要素が重なる場面と接する場面（不透明 1 と半透明 0.5、太さ 1 と 3）と、errorbar の縦線と端の線の継ぎ目の画素が、要素を 1 つずつ記録の順に重ねた CPU の基準と、各チャネルの差で、1 要素が覆う画素で 1 以内、2 要素が覆う画素で 2 以内、3 要素以上が覆う画素で 4 以内に一致し、記録を逆順にした基準とは一致しない。同じ色の半透明の 2 要素が重なる画素は 1 要素の画素より濃く、同じ要素を定数の色の層で描くと濃くならない。描画の呼び出しは層に 1 回で、要素の数によらない。破線（オン・オフ 1 組）の rule・segment・errorbar が、同じ CPU の基準と同じ差で一致し、errorbar の縦線の破線が端の線の隙間の画素を覆う継ぎ目（太さ 3、破線 (4, 2)、端の線の半分の長さ 2）も一致する（Issue #799 の決定 4、Issue #810 の決定 2）。flip した errorbar（端の線が y の向き）と、長さ 0 の errorbar（YMin = YMax）の flip ありとなしが、同じ CPU の基準と同じ差で一致する（Issue #799 の決定 6）。`Cap` が `Butt` と `Square` の rule・segment・errorbar と、3 区間以上の破線の rule・segment・errorbar が、R4 の 32 点の標本で要素ごとに求めた CPU の基準（要素を 1 つずつ記録の順に重ねる）と同じ差で一致し、errorbar の継ぎ目の画素が二重に合成されない（Issue #799 の決定 5・7）。polar（Core と WARP）: theta = x と theta = y の polar のパネルの rule・errorbar の記録が、部品 0 の放射線と弧、端の線の角度の半分か物理画素の半分の長さ、一周の円を持ち、1 要素 24 B で、131,072 要素の 1 フレームの送りが 3,145,728 B であること。rule・errorbar（実線、1 組の破線、3 区間以上の破線、`Round`・`Butt`・`Square`）が、弧への距離と弧の長さで測った破線で要素を 1 つずつ記録の順に重ねた CPU の基準と同じ差で一致し、扇の境の画素と errorbar の弧と放射線の継ぎ目の画素が二重に合成されないこと（Issue #810 の決定 8）。らせんの segment が、両端の (θ, ρ) と最初の弦の番号の記録（数の色は 24 B、定数の色は 20 B）から、シェーダが作る弦で描かれ、弦の鎖を倍精度で作った CPU の基準と同じ差で一致し、弦の継ぎ目が丸い結合、端の形が segment の両端だけ、破線が鎖の長さに沿うこと（3 周の長いらせんを含む）。数の色の画素が近くの弦だけを見ても同じ絵になること（放射線の segment、周の間が太さより狭いらせん、1 周を超える角度の刻み、減る角度、半周に近い弦、1 周に近い刻みで減る弦、全部を見る数弦の segment。Issue #810 の決定 20）。破線が弦の継ぎ目ちょうどか、そのすぐ先で終わっても、継ぎ目が丸い結合の扇しか足さないこと（17 弦の放射線、破線 (3, 2, 1, 2)、butt）と、粗い数弦の 1 組の破線の位置が弦の長さの和であること（1 rad の弦 3 本）。定数の色は、交わる segment の和集合を 1 回だけ合成し、R8 の被覆を 8 ビットに丸めた基準と一致すること（Issue #810 の決定 3・10・15）。カテゴリの x（Core と WARP）: 数の色のカテゴリの x の rule と errorbar が行ごとに 1 要素を行の順に記録し、同じ CPU の基準と同じ差で一致する。行の総数 131,072 の層は通り、131,073 の層はコンパイルで「行 R3e3」を書いた `InvalidOperationException`（Issue #810 の決定 4）。ヒットテスト（Core）: 数の色の errorbar の `HitTest` が、記録で写した画素の総当たりの基準と一致する。数の x とカテゴリの x の `X` と `XY` で、1 つの画素列に 65 行以上ある場合、見える要素が 4W を超えて端の線を描く場合（端の線への距離で答える）、x の同じ要素（後の行に答える）を含み、色か端が NaN の要素と画面の外の要素に答えない（Issue #810 の決定 1）。計測（行 R3e4 の実装）: 全高の rule と errorbar の 131,072 要素（1,920 × 1,080、太さ 1、不透明）と、segment と polar の 131,072 要素の GPU 時間を、低いクロックの段も含めて測り、要件 P-3 の 1 フレーム p95 16 ms と比べる。超えたら、要素で描く上限を下げるかをオーナーに問う（Issue #799 の決定 3、Issue #810 の決定 3・8）。記録の段の時間を 24 B と 32 B の記録で比べる（Issue #810 の決定 6）。polar の segment の GPU 時間を、シェーダが弦を作る形と前の小片の形で 20 組交互に比べ、定数の色の破線の segment の最悪（segment ごとに 8,192 弦）を実線と比べる（Issue #810 の決定 15、Issue #816） |
| 大きなデータの道（R3e3） | 密度の量（Core）: segment の線の長さと rect・bar の覆う面積が、乱数の要素で総当たりの基準と一致し、絵がワーカーの数によらず同じである（1 つの帯に 2^20 個を超える要素がある絵を含む）。1 画素より細い rect と短い segment の量が 0 にならない。道（Core）: 131,072 要素の層が今の道、131,073 要素の segment・rect・数の色の bar（数の x とカテゴリの x）と、数の色の rule・errorbar がこの道になり、例外を投げない（数の x の bar の見える棒が 131,073 のフレームを含む）。`Draw` の 3 つの値で、画面内の要素の数の上限と 131,072 の両側の画面が要素か密度を描き、`Auto` は 0.8 倍まで密度のままでいる。要素で描いた画面の記録とヒットが、画面の近くの行だけを持つ小さな層と一致する。密度のヒットが、画素の範囲と平均を返す。待たないエンジンが、索引の前に標本の絵、動く間に動かした絵を出し、止まると待つエンジンと同じ画素になり、止まったフレームの確保が 0 B。基準線・幅・x を変えた bar が、待つ計画と待たないエンジンの両方で、作り直しの間も絵を欠かさず、新しい計画と同じ記録と絵になる。65 パネルのファセットが描け、1 パネルの 65 系列は例外になる。パネルの外の errorbar の端の線を描かない。polar のパネルの 131,073 要素の層が例外のまま。空の層とすべての要素が NaN の層の各段 |
| 塗る画素と記録の時間（R3e5） | 量（Core）: 切り抜いた矩形・線・errorbar・polar の弧と放射線の画素が、手で計算した値と一致する。パネルの外、NaN の端、NaN の色の要素は 0。切り替え（Core）: 全画面の矩形が、時間の中では 1 枚ずつ、超えると密度になり、密度の値が全部の要素を総当たりした基準と一致する（9 つの Geom）。CPU 時間だけで超える 2 層で、片方が密度になる。重なる 2 層では、時間の長い層が順によらず密度になる。図の 2 つのプロットも足す。131,072 を超える層の拡大した画面も、`Auto` と `Elements` の両方で、時間を超えれば密度になる。倍率を上げ下げする 120 フレームで描き方が 2 回だけ替わり、境目の ±5 % の往復では多くても 1 回しか替わらない。予測が 14.1 ms の 2 倍以上の層は、待たないエンジンのどのフレームでも要素を描かない。場所をワーカーが求める層（カテゴリの bar・rule・errorbar、既定の幅の bar）も、最初のフレームから同じである。毎フレーム伸びる表の層は、最初の絵の後、要素を描かない（6 つの Geom）。要素を描いた後にもう一度密度になる層は、要素より前の絵を出さない。ほかの層との和で密度になった伸びる層は、入れ替わっても要素に戻らない。要素の層は、点の層が予算の 80 % を超えて使っていても戻る。要素を代わりに描くフレームから比を取らない。同じキャッシュのほかの計画の CPU 時間が和に入る。伸びる表の層を長さごとに数え直す。クロックの比が上がると密度になり、印のないフレームではならない。分けた層は 1 枚の密度になり、画素が系列を答える。polar（Core）: 超えた rule・errorbar・segment が、行の番号が 2 の累乗で割り切れる要素だけになり、ヒットテストは何も答えない。確保（Core）: 静かなフレームと、毎フレーム動かすパンの記録が 0 B。WARP（D3D11）: 時間の中の層の画像が、数えない大きさ（64 行）の 2 層に分けて描いた画像と、全バイト一致する（直交座標の rect・bar・segment・rule・errorbar と、polar の線 3 つ） |
| 大きさと形のチャネル（R3f） | 仕様と検査（Core）: `Scale.Size`・`Scale.Shape` の既定、`WithRange`・`WithShapes` の引数の例外、§4.8 の「検査（行 R3f）」の各例外（カテゴリの `SizeBy`、数の `ShapeBy`、参照と長さ、7 カテゴリの `ShapeBy`（6 は通る）、層の間で違うカテゴリの並び、`with` で入れたスケールの範囲・形の並び・null）。大きさ（Core）: 直径が √(min² + t(max² − min²)) であること（domain の両端・真ん中・外の値、幅 0 の domain、log の中のスケール、NaN の点を描かないこと）、domain が `SizeBy` の列の範囲の和で、列の版が変わると学び直すこと、2 つの層が 1 つのスケールを共有すること。形（Core）: カテゴリ i の点が `Shapes[i]` で記録されること、使われないカテゴリが番号を詰めないこと、`WithShapes` の並びに従うこと。記録（Core）: `DrawMarkers` の点ごとの形の引数の例外、空の並びが `style` の値になること、点ごとの直径と形が `MarkerInstance` に入ること。CPU の道: カテゴリの `ColorBy` で分けた部分とファセットで集めたパネルの点が、自分の大きさと形を持つこと。索引の道: `ShapeBy` で分けた部分がそれぞれの形で `DrawResidentMarkers` に記録されること、別の列の `ColorBy` と `ShapeBy` が行のある組ごとの部分になること、組 × パネルが 65 で例外（64 は通る。行 R3d3 で外す）。ヒットテスト: 大きい点と小さい点が並ぶ層で、XY のモードが各点の半径で答えること。凡例（Core、偽の `ITextBackend`）: 形の凡例の行と印、同じ列の色と形が 1 つの凡例になること、別の列なら 2 つになること、大きさの凡例の値が 3〜5 個で直径が写像のとおりであること、同じ数の列の色で円が塗られること、帯の幅がそれらを含むこと。差分: 参照・domain・範囲の変更が §4.2 の段でやり直すこと。注釈: 6 つの形のマーカーが `DrawMarkers` に記録されること。WARP のゴールデン画像: 6 つの形（直径 4・9・24 DIP、不透明と半透明）、`SizeBy` と `ShapeBy` の散布と凡例、flip、索引の道の `ShapeBy`、注釈の 6 つの形。形の被覆（WARP）: 6 つの形を直径 4・9・24 画素で、中心の画素の端数を 3 通りに変えて描いた画像の各画素が、§5.1 の被覆の式を画素の中心で求めた値と 1/255 以内で合うこと（シェーダが式のとおりであること）。式の確かめ（同じ試験の参照の式を CPU で求める。GPU は使わない。中心の端数は 9 通り、面積は形の定義を 1 画素に 16 × 16 の標本で数える）: 被覆の和と形の面積の差が、箱の周（4 × 直径）× 0.15 画素² 以下であること（§5.1 の「被覆と面積」の表の最大に対して、直径 4 で約 1.5 倍、直径 9 と 24 で 2 倍あまり。面積の 1 % では判定しない）。`MarkerShape` の全部の値が検査を通り、最大の次の値が例外になること（点の層、注釈、`DrawMarkers`）。Zero-Alloc: `SizeBy` と `ShapeBy` の CPU の道、`ShapeBy` の索引の道、形と大きさの凡例（数える前にガベージコレクションを入れる） |
| カテゴリの密度の合成（R3d1） | 検査（Core）: カテゴリの `ColorBy` で分けた層の `DensityMap` が層の番号を書いた `ArgumentException` になること（131,072 行以下と、超える層の両方。ビルダと `with`）。数の列の `ColorBy` とカテゴリのない層の `DensityMap` は通ること。記録（Core）: カテゴリの密度が中間テクスチャへの加算と 1 回の解く段に記録され、部分の順を入れ替えても記録の中身（解く段の入力）が変わらないこと。WARP（D3D11）: 2 つのカテゴリの重なるビンの色が Σ c_k · color_k / Σ c_k（sRGB の値）、不透明度が合計の t × `Opacity` であることを、CPU で求めた値と 1/255 以内で比べる（3 つの `DensityNorm`、Σ c = 0 は透明）。部分の順を入れ替えた 2 つの仕様の画素が、1 チャネルで 1/255 以内で合うこと（`float32` の和の丸めの差。§5.5.2 の「積み方」）。同じ仕様を 2 回描くと同じ画素になること。部分がみな同じ色の層（層の `Color` と `ShapeBy` で 3 つの部分。どの部分も同じ範囲を持つデータで、ビンの格子が重なる）が、同じ点を 1 つの部分で描いた密度と 1 チャネルで 2/255 以内で合うこと（色の表の 256 段と切り捨てた不透明度と t の差、§5.5.2 の「同じ色の部分」）。選んだ水準のタイル・祖先のタイル・葉の塗りが混ざる画面で、同じ密さが同じ色になること（広さの正規化）。喪失の後に中間テクスチャを作り直して同じ画素になること。ゴールデン画像: 3 カテゴリの重なる密度（行 R3b1 の「3 カテゴリに分けた層の密度」を置き換える）。Zero-Alloc: カテゴリの密度の全体表示と拡大。合計の上端 m（GPU の縮約）: 2 つのカテゴリの濃いビンが重ならず、画面の中の合計の最大が、部分の上端の最大より大きく部分の上端の和より小さいデータで、最も濃い画素だけが t = 1 になること（上の色と不透明度の比べで確かめる）。画面の外のもっと濃いビンが m に入らないこと。2 つの層の m が混ざらないこと |
| エンコードの列（R3d2） | エンコードの写し（Core、`PointEncodingsTests`・`PointCodeTests`・`PointEncodingsLifetimeTests`）: 4 B の色の番号と直径が、写しの元の位置で引いた列の値を CPU のスケールで写した色と直径と同じであること（どの型の列でも、索引に入らなかった点、n = 0）。色の番号が、k / 256 とその隣の `double` で、`Reverse` でも `ColorMap.Map` と同じであること。1・3・8 本のワーカーで同じバイトになること。列の版とスケールが変わると、索引を作り直さずに作り直し、写しを使い回すこと。パスの途中の値の変更、破棄、読みの例外、一時ファイル。直径の 2 乗の平均が総当たりと同じこと。平均の色のタイル（Core、`MeanTilesTests`）: 各ビンの数と平均が総当たりと同じこと（欠けた色と大きさ、時刻、`double` の端に近い値、定数）、親と子のタイルが一致すること、上限を超える水準を作らないこと。検査: 131,073 行の数の列の `ColorBy` と `SizeBy` が例外にならないこと（行 R3a と R3f の「131,073 行」の項目は、この行で外し、この項目に替える）。数の色（Core の `EncodedPointTests`・`PaintedTileTests` と WARP の `EncodedPointRenderTests`）: 頂点シェーダが、`Reverse` でも 4 B の色の番号の色を引くこと（domain の両端と外、diverging の中点）。写像だけを変えた仕様でエンコードのページを送り直さず、domain を変えた仕様で送り直すこと。NaN の値とカテゴリの欠けた点を描かないこと（点が重ならない場面で、CPU の道と同じ画素。違う色の点の重なりは描く順による、§5.5.2 の「描く順」）。大きさ: 点ごとの直径が行 R3f の写像のとおりであること。常駐: 1 フレームの送りが点とエンコードの組で 4 組までで、エンコードのない層は 5 ページのままであること。全部が常駐するまで暫定であること。数の色の密度: ビンの色が値の平均の色で、NaN の点を和にも数にも入れないこと（画素を総当たりの平均と比べる。欠けた大きさだけを持つ層は、描く点の数だけを数えること）。ヒットテスト: 描かない点を答えず、点ごとの半径で届く点を答え、密度のビンが平均を答えること。x か y を変えた間も色と大きさの付いた前の絵を描くこと。131,072 行を超えて伸びる表の層が、エンコードまでできてから入れ替わること（`PlotGrowthTests`）。`Auto` の直径が 2 乗の平均の平方根であること。デバイス喪失の後に同じ画素になること。WARP のゴールデン画像: 索引の道の数の列の色と `SizeBy`、数の色の密度。Zero-Alloc: 索引の道の数の色と `SizeBy`、数の色の密度 |
| 1 つの索引と保管庫（R3d3） | 部分（Core）: カテゴリの `ColorBy` と `ShapeBy` の層が、パネルごとに 1 つの索引で描かれること。65 カテゴリと 256 パネルの層が例外にならないこと（行 R3a の「65 の部分の層」と行 R3f の「組 × パネルが 65 で例外」の項目は、この行で外し、この項目に替える）。点の色と形の番号がエンコードから引かれ、行 R3a・R3f の分けた部分と同じ画素になること（WARP。点が重ならない場面で。違う色の点の重なりは描く順による、§5.5.2 の「描く順」）。確定のスナップショットが粗い点の数を持たず、`Count` と描画と粗い密度のヒットテストが変わらないこと。粗い密度（Core）: 色のカテゴリで分けた層が、1 つの索引の粗いスナップショットが公開された時点で、全部のカテゴリの粗い密度を暫定で描き、ほかの索引の完全な構築を待たないこと（Issue #499 の決定 23。時間は §9 で要件 P-15 と比べる）。保管庫: 同じ x・y・変換・範囲・行の範囲の 2 つの層と、図の 2 つのプロットが 1 つの索引を使うこと。鍵のどれかが違えば別の索引になること。見た目とスケールの変更、層の追加で索引を作り直さないこと（新しい計画が取ってから古い計画が放す）。参照が 0 になったら `Dispose` すること。エンコードの写しを（スナップショット、列、列の版）で使い回すこと。Zero-Alloc: 1 つの索引で描く 8 カテゴリの層 |
| 密度タイル（C3b） | `DensityTiles`（Core）: すべてのタイルのすべてのビンが、写しの点を総当たりで数えた値と一致する（一様、入れ子の塊、同じ位置の点の葉、上限で止まった葉、有限でない点を含むデータ。葉 16 点、単位 256 行、`TotalShare` は上限なし。入れ子の塊は水準 24 より深いセルにも `DensitySplit` を超える点を持ち、象限を 256 点ずつの仕事に分ける）。タイルを持つのは、点の数が `DensitySplit` を超え、水準が 24 以下の `Inner` のセルだけである。親のタイルの象限が子のタイルの 2 × 2 の和と一致する。幅: いちばん大きいビンがちょうど 255・256・65,535・65,536 のタイル（その数の点を 1 か所に置き、ほかの点はそのビンに入れない）で幅が 1・2・2・4 バイトになり、どの幅でも値が総当たりと同じ（飽和しない）。`uint` と `ulong` の境は、幅を決める関数で見る。上限: `DensitySplit` を小さくして見積もりが 10 % を超えるデータで、表と密度タイルの合計が元データの 10 % 以下、粗い水準から割り当て、止めた水準より深いセルがタイルを持たず、実際の大きさが見積もり以下。`TileCount` と `ByteCount`。`TryGetTile`: タイルを持つセルで真とそのタイル、持たないセルで偽、範囲の外の `level` で `ArgumentOutOfRangeException`、0 B。公開: 付く前は `Tiles` が null で、すべてできてから 1 度だけ付き、`Version` が増える。タイルを持つセルのない索引（点の数が `DensitySplit` 以下、点のない索引）で、`TileCount` が 0 の `DensityTiles` が付き、`Version` が増え、状態が「完了」になる。状態が「書き込み」→「密度タイル」→「完了」と進み、`Completion` と `IsComplete` は密度タイルの後になる。密度タイルの間の `Invalidate`（続けて作り直す）、失敗（確定のスナップショットはタイルなしで残る）、`Dispose`（公開せず、版が進まず、借りていた確定のスナップショットが読める）。ワーカー 1・3・8 本でタイルがバイトまで同じ |
| 3D の線（K3） | 構築（Core）: 区間が 2^14 頂点で、境界がチャンクの境界に重なること。節点が 1 頂点 8 B（誤差の 3 つの半精度と区間の中の位置 2 B）で、誤差が区間の包む箱の幅で割って半精度に切り上げた値であること。NaN の切れ目が区間を切らず、切れ目をまたぐ弦を取り出さないこと。上限（Core、試作の検算と同じ総当たり）: ランダムウォークとノイズのあるらせんの 1e6 頂点で、オービットと zoom-x・zoom-z・zoom-xyz の各フレームについて、取り出した線から 1 画素の上限を超える頂点も、区間の包む箱で覆われない頂点も 0 であること（軸ごとに倍率が違う画面を含む）。取り出し（Core）: 8 本の取り出しの弦の集合が 1 本の取り出しと同じであること。温まった後の取り出しが確保しないこと。フレームの外の取り出し（Core、偽の時刻）: フレームが取り出しを待たずに最新の終わった結果を描くこと、取り出しが出ている最新の視点を取ること、同じ視点を 2 回取り出さないこと、取り出しが `PlotWorkerPool` のワーカーで走ること。古い視点の線を描くフレームが暫定（`IsProvisional`）を返し、今の視点の線が届いたフレームで暫定でなくなり `ProvisionalChanged` が出ること。ヘッドレス（WARP）: 回す途中の視点の描画が今の視点の取り出しを待ち、取り出しを遅らせても速めても同じ画素になること |
| 3D の座標系・深度・操作（K1） | 仕様と検査（Core）: `Camera3D` の仰角が [−π/2, π/2] の外・有限でない角、`Projection3D.Perspective` の 0・π・負・NaN で `ArgumentOutOfRangeException`。`default(Camera3D)` と `default(Projection3D)` が正射影の有効な値。カメラの行列（Core）: 画面の右と上の向きが §13.2 の「行 K1」の r と u の式どおりで、仰角 ±π/2（上の視点では x が右・y が上）でも有限の正規直交の基底になり、仰角 ±(π/2 − 1e-6) の基底との差が 1e-5 以下であること。近い面と遠い面が外接球に接し（箱の 8 つの角の深度が [0, 1] の中、球の手前と奥の点が 0 と 1）、視野角 0.99π でも近い面が正であること。箱の角の画素と深度が、行列を 1 つずつ掛けた `decimal` の参照と合うこと（視野角 1e-12〜0.99π と正射影、横長と縦長のパネル。画素は倍精度で 1e-9、`float` の行列で 0.01 以内）。外接球の輪郭がパネルの短い方の幅にちょうど収まること。箱の縦横比（1:1:1、4:4:3 など）で、半分の大きさの長さが √3、比が元のまま、0・負・有限でない比で `ArgumentOutOfRangeException`。箱の外の切り取り（Core）: 点は、面の上と 1 刻み外を含む値の組で、1 行ずつの比較と一致する。線は、格子の上の乱数の線を分数で切った参照と、頂点の数・順・元の行の番号が一致し、線に沿った標本でも同じ所を覆う。面の上の行、箱を横切る線分、角に触れるだけの線分、有限でない行、1e300 離れた行を含む。§13.2 の「行 K1」の検査の各 `ArgumentException`（3D の層の `Z` が null、2D の層の `Z` と `ScaleZ`、3D の point と line 以外の層、131,072 + 1 行の層と 131,072 行の層が通ること、flip・polar・二次軸・Position・Stat）。3D の line が x の単調でない行を行の順に結ぶ。`Transform3D`（Core）: 16 個でない行列・3 個でない原点か差・有限でない要素か差・負の幅で例外、添字の範囲の外で `ArgumentOutOfRangeException`、`SetTransform` の前の 3 成分のコマンドと `Clear` の後が何も描かない。位置の精度（Core）: データ [0, 1] を幅 1e-6 まで拡大したビュー（下端の小数部が 0.5 ほど）で、エンジンが渡す `Vector3` と `float` にした行列で写した画素が、倍精度で写した画素と 1,920 画素の箱で 0.01 画素以内で合うこと（`float` の丸めは 1e-4 画素ほどで、行列の積と遠近の割り算の丸めの数回分を足しても届く。`float` で計算する CPU の参照で比べる）（起点に差 δ を入れない形では約 100 画素ずれる場面）。記録（Core）: `DrawPolyline3D`・`DrawMarkers3D` が 2D の記録を変えない（2D だけのリストの記録が行 K1 の前と同じ）、名前のない `DepthMode` で例外、2D と 3D を混ぜたリストが記録の順に描かれる。D3D11（WARP）: `Float32` の描画先が作れて `Clear` が深度を 1 にする。深度のない描画先に `None` でない深度のコマンドで `ArgumentException`、`None` なら描く。深度のテクスチャのある描画先で 2D の画素が深度のない描画先と同じ。3 成分の線と印が CPU の参照（1 画素 16 × 16 の標本の z-buffer）と、統計の上限の中で合うこと（Issue #513 の決定 3、ADR 0004）。誤差は画素ごとの R・G・B の |GPU − 参照| の最大（0〜1）で、数えるのは参照で図形の標本を持つ画素から 3 × 3 の近くの画素（触れた画素）である。線（`TestWrite`、`postpass`）は平均 0.05 以下・p99 0.35 以下・0.5 を超える画素が触れた画素の 0.05 % 以下、印（`TestWrite`、`half`）は平均 0.08 以下・p99 0.35 以下・0.5 を超える画素が 0.01 % 以下。触れた画素の外の誤差の最大は、線が 0.07 以下、印が 0.16 以下（Issue #513 の決定 6。深度を広く書きすぎて面を隠す退行を見つける。WARP の最も悪い値は線 0.063、印 0.149）。場面は試作と同じ形（線は結び目と酔歩、面 z = 0 を前と後に描く。印は一様な点の直径 4 px と 10 px と結び目の 10 px）で、上限は WARP の最も悪いフレーム（線 平均 0.048・p99 0.344・0.030 %、印 平均 0.076・p99 0.328・0.0052 %）を切り上げた値である。誤差の最大は 1 画素で決まる（線で 0.87）ので判定に使わない。決定性は別に、WARP で 2 回描いた画素の SHA-256 が一致すること。軸の箱（Core、偽の `ITextBackend`）: 方位角と仰角の格子（真横の 3 つの向きと ±π/2、立方体でない箱、3 つの射影を含む）で、描く面と軸の線の辺と目盛りの向きが、matplotlib v3.10.0 の `_get_coord_info`・`_get_axis_line_edge_points`・`_get_tickdir` を写した基準と一致し、面とグリッドがデータの層より前、軸の線と目盛りが後に記録される。仕様から描く層（Core、行 K1c）: `BoxRatio` の 0・負・有限でない比で、描くときに `ArgumentException`。点の層と線の層の画素が、倍精度のカメラの参照で写した位置と合うこと（幅 1e-6 まで狭めた domain でも 0.01 画素以内）。箱の外の行と有限でない行が点に出ず、線がそこで切れるか箱の面で切れること。色・大きさ・形の列が、残った行の元の番号で読まれること。同じ仕様のフレームが層を記録し直さず、カメラと縦横比の変化が層の列を読み直さないこと。z の domain が層の全部から決まり、ファセットの `Fixed` で共有され、`Free` でパネルごとになること。箱の面とグリッド、データ、軸の順に記録されること。ワーカーで記録する線（`LineJobs3D`）が、仕事の境の前後の行数を含めて、1 つのスレッドの記録とバイトまで一致し、ワーカーの中の `Forward` の例外が描く呼び出しから出ること。いろいろな方位角・仰角・箱の比で、目盛りの線が軸の辺の上から出て、ラベルどうしが（別の軸のものも含めて）重ならず、間引いた後の間隔が n 目盛りかその倍数であること。軸の題名が図の中にあり、1 × 1 画素の描画先でも描けること。2D と 3D のプロットを 1 つの図に並べたとき、2D の側の操作が変わらないこと。3D のパネルの場所が `Figure` で、行 K1d までビューの操作が断られるか何もしないこと。ゴールデン画像（WARP）: 点、破線を含む線、ファセットの 3 枚。ビューと操作（Core、偽のバックエンド、`InputScript`）: 3D のパネルで `TryGet2D` が偽・`TryGet3D` が真、2D で逆。`Set2D` と `Set3D` の取り違えで `InvalidOperationException`。左ドラッグの回転で方位角と仰角が §13.8 の量と向きだけ動き（右へで方位角が減り、上へで仰角が減る）、仰角が ±π/2 で止まり、方位角は留まらない。右と中のドラッグで範囲だけが動きカメラが動かない。ホイールで 3 つの範囲が同じ倍率で箱の中心のまわりに変わる（カーソルの位置によらない）。軸の帯（`AxisZ` を含む）の上の操作がその軸だけ。キー `1`〜`4` の視点（方位角 4π + 0.1 から上の視点へは、−π/2 でなく今の角に最も近い −π/2 + 4π へ短い向きに回り、その値で持つ）、ダブルクリックと `Home` が範囲と仕様のカメラに戻す。カメラの補間: 決まった視点・全体表示・戻る・進むで、`ZoomAnimation` の途中の方位角が短い向きにあり、終わりに行き先の値そのものになる（方位角を 3 周回した後の戻るを含む）。透視と正射影の間で、箱の角の画素がコマごとに連続に動き、終わりの直前の画素が正射影の画素と合う。真横の視点から何周回しても、選ぶ面と辺が変わらない。3D のパネルの `PixelToView`・`ViewToPixel` で `ArgumentException`。`ZoomToRect` と `Rotate` の取り違えで `ArgumentException`、`RectangleZoomTool`・`SelectionTool`・`MeasureTool` が 3D で `Ignored`、`HoverTool` が 3D で十字線を描かずヒットの印とツールチップを描く。履歴: 回転のドラッグが 1 項目で、戻る操作で視点が戻る。リンク: 3D どうしで `View` がカメラも写し、2D と 3D の間は x と y だけ。ヒットテスト（Core）: 131,072 行の 3D の点と線で、倍精度で写した画素の総当たりの基準と一致し、フレームが求めて持った画素の並びを読んで `HitTest` が写し直さないこと（回転の後のフレームで並びが新しい行列のものになること）（`X` も `XY` と同じ、同じ距離の式、深度で隠れた点にも答える）、`SeriesHit.Z` が行の値で、2D の層では NaN（`default(SeriesHit).Z` は 0）。ゼロアロケーション: 3D の層を描く定常状態のフレームと、回転・パン・ホイールのフレーム、`TryGet3D` が確保しない |
| 3D の点と八分木（K2） | 構築（Core）: 元の点がどれか 1 つの節点にだけ入ること（加法方式）。子のある節点の点が 64³ = 262,144 以下で、格子の 1 つのセルに 1 点であること。ワーカー 8 本と 1 本で、節点の表と写しが同じバイトになること（不変条件 11）。CPU の写しは節点の中で Morton の鍵の順、GPU に置く点は節点の中で優先度（シャッフルした入力の順）であること（§13.3）。選択（Core）: 選んだ点の数が予算を超えず、次の節点で予算を超えるところで止まること。同じ視点と予算から同じ節点の集合になること。ページ（Core）: どのページも 8,388,608 点以下で、1 つの節点の点が 1 つのページに収まり、節点のビューが自分のページの中にあること。レイのヒットテスト（Core）: 答えが全点の総当たりと同じ点であること（画面の距離が最も近い点で、d + 0.5 画素の中では元の行の小さい方。描いていない節点の点と、深度で隠れた点にも当たる）。行が進むほどカーソルに近づく線でも同じで、測る点と比べる回数が点の数に比例する上限の中にあること。箱の面かパネルの辺が最も深い段の立方体を通るとき、見える点を答えること。131,072 行の層と 131,073 行の層で、同じ点とカーソルに同じ行を答えること（行 K1 の小さい道と八分木の道）。描画（WARP）: 同じフレームを 2 度描いて同じバイトになること |
| `Group`（R3g） | 検査（Core）: `default` と別の表の列、カテゴリでない列、Stat の層の `Group`、rule・segment・errorbar・Density・Smooth の builder の `Group` が `ArgumentException`。257 カテゴリの `ColorBy` は `Group` があっても例外のままで、文が密度を予告しない。カテゴリの x で 2^24 セルを超える層の例外と、使われないグループを数えないこと。記録（Core）: 300 グループの line と step（3 つの向き、数の x と等間隔の x とカテゴリの x）が、グループごとの行だけの列を持つ層を並べた図と同じ記録になる（行が区間に並ぶ、混ざる、欠けのある並びのそれぞれと、4W を超える行の系列）。`ColorBy` と一緒なら組ごとの層と同じで、凡例は色のカテゴリだけ。凡例が分けない層と同じ。ピラミッドが 1 つであること。ヒットテストが系列ごとの層と同じ値と距離を返し、行が元の表の行で、番号がグループ（色 × グループの数 + グループ）であること。x の範囲と矩形の選択の行が総当たりと一致し、強調が同じ線を引くこと。見た目の変化で作り直さず、列の版で集め直し、`Group` の列の変化で作り直すこと。フレームの外の作りと集め直し（行 W1b2 の項目に足す）。動くビューの定常状態で 0 バイト。M4（Core）: 1〜1,000 行の区間の点が、その行だけの列の点と同じこと。ホバー（Core、`GroupHoverTests`）: 既定のホバーが、隣り合う行の間に描く線を総当たりしたいちばん近い 1 本と、その近いほうの端の行に一致し、半径の中になければ空であること（line と 3 つの `StepMode`、区間と混ざる並び、色あり・なし、NaN の切れ目あり・なし、線形と log の x、カテゴリの x。両端が半径の外にある線分、パネルの外の行、切れ目をまたぐ所、両隣とつながらない点を含む）。1 画素に約 100 行ある系列で、選んだ線までの距離が総当たりから半画素の内であること。点の間の線の上で、`XY` と `HitTest` が答えないこと。等しい距離で後の系列。`Group` のない層、`ColorBy` の層、2 つの `Group` の層を混ぜた図と、最初のバッファ（16 件）を超える図の、層ごとのヒットの数と、`X`・`XY` を指定したときの数。§6.5 の表の書き方のツールチップが、点（CPU の道と、色・形・両方で分けた索引の道）、area、band、棒（塗りだけ、カテゴリの x）、負の側のある積み上げ、errorbar、移動平均の線で出ること、数の `ColorBy` で名前が出ないこと、ファセット、カテゴリの x。リンクのメンバーの印。3,000 グループの温まったマウスのフレームで 0 バイト、ヒットは 1 つ |
| 追記（C4a） | 列（Core）: `float`・`double`・`long` などの列に、バケット（64・512・4,096）とブロックとチャンクの境をまたぐ大きさで追記し、値・統計・LOD・M4 の結果が、同じ行を持つ、追記しない表と一致する。末尾の NaN、減る x。1 回の追記の例外（値の数の違い、2 度の `Write`、書いていない列、ほかの表の列、等間隔の列、終わった追記、2 つ目の書き手、`Dispose` の後）と、`Commit` しない追記が何も変えないこと。別のスレッドの読み手が、公開した行数の値を全部見ること。計画（Core、偽のバックエンド）: 追記しながら描いた記録が、同じ行数の追記しない表の記録と一致する（line・step・area・point、等間隔と保存した x）。追記と描画を別のスレッドで同時に流したフレームが、そのフレームの行数の表の記録と一致する。131,072 行をまたぐ point・rect・segment・数の色の bar の層と、Stat・積み上げの層が、前の絵を暫定として描いてから替わる。追記を続けて索引を取る層を何度も差し替える間、その層を描かないフレームがない（キャッシュに 2 つ分の空きがあるとき）。空きがなくても差し替わる。画面がフレームごとに動いても、作りかけの絵をやめない。行の数の上限を超えた層だけが失敗する。`CheckRows` が増えたときだけ真になる。ラベルの変わらない追従のフレームの確保が 0 バイト |
| 3D の面の段と選択（K4 の 1 本目） | Core: 段のずれと縫う三角形のずれが、元の格子と三角形の辺の交点を全部調べた値と同じこと（等間隔・非等間隔・減る向き・64 の倍数でない大きさ）。どの形の索引の列もタイルをちょうど 1 回覆い、粗い辺の奇数番目の頂点を使わないこと。段の組のどれでも、共有する辺の両側が同じ格子の点と同じビットの高さを使うこと。選んだタイルの三角形が格子をちょうど 1 回覆い、外の縁を除くどの辺も 2 つの三角形が共有すること。隣との段の差が 1 以下であること。画面上の誤差が、描く三角形と元の面を射影して測った距離を下回らず、予算がなければ上限以下であること。予算を超えないことと、誤差の大きい方から分けること。誤差が同じなら番号の大きいタイルから分けること。欠けの範囲が元の格子と同じになること。有限でない高さがある面（欠けの隣の辺、ブロックより広いセルの角、乱数で置いた欠け。段 8 まで、行と列の両方の向き）でも、ずれと欠けの大きさが全部の交点を調べた値と同じで、画面上の誤差が実際の距離と欠けの大きさを下回らないこと。差か傾きが `double` に収まらない高さで、ずれが無限大になること。値かスケールを変えた後と、失敗した後の段が、作り直した段と同じバイトになること。ワーカー 1・2・7 本で同じバイト・同じ選択になること（不変条件 11）。温まった選択とタイルの写しが確保しないこと |
| 追従（C4b） | エンジン（Core、偽のバックエンド）: ビューのある 4 つの軸の `FullRange` が、同じ行の追記しない表をビューなしで描いた範囲と一致し、`FullRangeChanged` が行の増えたフレームに 1 回だけ出る。ホイール・パン・`SetView`・`StopFollowing` で操作した軸だけが止まり、リセットでまた動く。リセットの補間が、途中で来た行の範囲へ向かう。直近の幅と行数の窓が、行の配列から求めた端と一致する（等間隔・保存・2^53 を超える `long`・log・反転・並びの崩れた x、チャンクをまたぐ行数）。`AutoRangeY` の y が、窓の行だけの表を描いた範囲と一致する（1 つの値だけの窓は、linear・`Zero`・nice・反転・log・symlog で）。x を止める・ホイール・パン・履歴・リンクで x にビューが付いた後は、行が増えても、y と二次の y が、そのビューに入る行の最小と最大に一致する。ファセットと polar では、y が全部の行の範囲のまま。y だけの操作が x を止めない（`AutoRangeY` があるときとないとき）。`StopFollowing` が二次の軸も止める。自由な x のファセットで、表の最後の行より前に終わるパネルが全部を描く。二次の x、ファセット、図、直近の端を持たない x。履歴の戻る、リンク、止まった画素のズーム。ラベルの変わらないフレームの確保が 0 バイト |
| ゼロアロケーション | 定常状態のフレームの経路のアロケーションが 0 バイトであること |
| ホスト | WPF のコントロールを実際のウィンドウで動かし、描画と入力を確かめる。Windows のみ |

テストは xUnit v3。CI は Windows がマージの条件で、Linux でも GPU の要らない層を回す。

### 10.1 画像の比較（`HyperPlot.Testing`、行 S3）

`src/HyperPlot.Testing`（`net10.0`）は、描いた画像を基準の PNG と許容差つきで比べる。HyperPlot のテストと利用者のテストが使うので公開し、テストの枠組み（xUnit）には依らない。参照するのは Core だけで、GPU にも OS にも依らないので、比較そのものは両 OS で動く。偽の時刻と入力の列の再生（§2.1）は、それを使う行で足す（`.cursor/rules/scope.mdc`）。

```csharp
namespace HyperPlot.Testing;

public readonly struct ImageTolerance : IEquatable<ImageTolerance>
{
    public ImageTolerance(int channel, long pixels);   // どちらも 0 以上。負なら ArgumentOutOfRangeException
    public int Channel { get; }                         // 1 画素の各チャネル（R・G・B・A）の差の許容差
    public long Pixels { get; }                         // Channel を超えてよい画素の数
    public static ImageTolerance Exact { get; }         // (0, 0)
    // Equals・GetHashCode・== と != を持つ
}

public readonly record struct ImageDifference(
    ImageTolerance Tolerance,   // 数えたときの許容差。Compare が渡されたものを入れる
    long PixelsOver,            // どれかのチャネルの差が Tolerance.Channel を超えた画素の数
    int MaxDelta,               // すべての画素とチャネルでの差の最大
    int FirstX,                 // 最初に超えた画素（行の順）。なければ -1
    int FirstY)
{
    public bool Matches => PixelsOver <= Tolerance.Pixels;   // 数えたときと同じ許容差で決まる
}

public static class GoldenImage
{
    public const string UpdateVariable = "HYPERPLOT_UPDATE_GOLDEN";   // 基準を書き直す環境変数の名前（下の「更新」）

    // 2 つの画像（前乗算を戻した 8 ビットの RGBA、行の間に詰め物なし）を比べる。ファイルに触れない
    public static ImageDifference Compare(ReadOnlySpan<byte> actual, ReadOnlySpan<byte> expected, int width, int height, ImageTolerance tolerance);

    // 基準の PNG と比べ、合わなければ実際の画像と差の画像を outputDirectory に書いて ImageMismatchException を投げる
    public static void AssertMatches(ReadOnlySpan<byte> actual, int width, int height, string baselinePath, ImageTolerance tolerance, string outputDirectory);
    public static void AssertMatches(HeadlessRenderer renderer, string baselinePath, ImageTolerance tolerance, string outputDirectory);
}

public sealed class ImageMismatchException : Exception
{
    // 例外の標準の 3 つのコンストラクタ（CA1032）と、(string message, ImageDifference? difference)
    public ImageDifference? Difference { get; }   // 基準がないときと大きさが違うときは null
}
```

- **比べ方**: 画素ごとに 4 つのチャネルの差の絶対値を取り、どれかが `Channel` を超えた画素を数える。超えた画素の数が `Pixels` 以下なら合う。許容差は `Compare` に 1 度だけ渡し、`ImageDifference` が数えたときの値を持つので、`Matches` は別の許容差で決められない（PR #67 のレビュー）。平均の差や PSNR のような全体の値は使わない。小さな場所の崩れ（線の切れ、端の 1 画素）が、画像全体の値に埋もれるためである（`design-decisions.md`）
- **許容差の数値**: 場面ごとに持つ。数値は、行 S3 の実装で、同じ場面を手元の WARP と CI の WARP（windows-latest）で描いた差を測ってから決め、その差と理由を記録に書く
- **基準の画像**: テストのプロジェクトの下の `Golden/<名前>.png` に置き、git で持つ。基準の変更は、PR の差分の PNG をレビューで目で見て承認する
- **更新**: 環境変数 `HYPERPLOT_UPDATE_GOLDEN` が `1` のときだけ、`AssertMatches` は比べずに実際の画像で基準を書き直し（フォルダがなければ作る）、合ったことにして返る。それ以外の値と、変数がないときは比べる
- **基準がないとき**: 実際の画像を `outputDirectory` に書き、`ImageMismatchException` を投げる。黙って基準を作らない
- **合わないとき**: `<名前>` は `baselinePath` のファイル名から拡張子を除いたもの（基準をどこに置いても同じ）。`outputDirectory`（なければ作る）に `<名前>.actual.png`（実際の画像）と `<名前>.diff.png`（差の画像）を書き、`ImageMismatchException` を投げる。差の画像は、`Channel` を超えた画素を不透明の赤（255, 0, 0, 255）に、それ以外を基準の画素の輝度を薄めた灰色（`255 − (255 − Y) / 4`、Y は Rec. 709 の係数で 8 ビットに丸めた輝度、不透明）にする。メッセージには、基準のパス、超えた画素の数と許容の数、差の最大、最初に超えた画素の位置、書いた 2 つのファイルのパスを書く。大きさが基準と違うときは、両方の大きさを書き、実際の画像だけを書く（差の画像は作らない）
- **PNG**: 書くのは `HeadlessRenderer` と同じ書き手（§7.5）。読むのは `HyperPlot.Testing` の internal の復号器で、§7.5 の書き手が書く形（8 ビットの RGBA、カラータイプ 6、インターレースなし、行のフィルタ 0）だけを読む。それ以外の形、壊れたチャンク（CRC の不一致、`IDAT` の展開の失敗、足りない長さ）は、理由を書いた `InvalidDataException` にする。外部のライブラリは使わない（§0 の表、`design-decisions.md`）。今テストの中にある復号器（`tests/HyperPlot.Core.Tests/Rendering/PngDecoder.cs`）をここへ移し、Core と D3D11 のテストは `InternalsVisibleTo` でそれを使う（チャンクの並びと CRC を見る §7.5 の PNG のテストも含む）
- **引数**: `actual`・`expected` の長さが `width × height × 4` でない、`width`・`height` が 1 未満なら `ArgumentException`。パスと `renderer` が null なら `ArgumentNullException`。基準の PNG が読めないとき（§10.1 の「PNG」の形の外、壊れたチャンク）は、`AssertMatches` は復号器の `InvalidDataException` をそのまま投げ、`ImageMismatchException` に包まない（合わないのでなく、基準のファイルが壊れている）。`AssertMatches(HeadlessRenderer, ...)` は、`renderer` の大きさで 1 枚分を確保して `ReadPixels` で読む（テストの経路で、フレームの経路ではない）
- **ゴールデン画像の場面**（`tests/HyperPlot.Rendering.D3D11.Tests`、WARP、Windows のみ）: (1) `HelloPlot` の場面（§2.1。4 系列の正弦波＋シードつきの雑音＋NaN の欠け、ピラミッド・`M4Batch`・格子・M4 の線、1,280 × 720）を 1e5 点で描いたもの。場面の組み立ては `samples/Shared` にあり、`HelloPlot` とテストが同じコードで描く。点の数を引数にし、欠けの位置と正弦波の周波数は点の数に対する割合で決める。場面を出す前と後で、`HelloPlot`（1e6 点）の PNG が画素まで同じことを、行 S3 の実装の PR で確かめる。(2) R2 の線の種類（太さ 0.5・1・1.5・3、破線、切り抜き、半透明の重なり）を 1 枚に並べた場面。R2 の各ケースは CPU の基準と比べているので（§10 の表）、画像では持たない。(3) 行 G1 の線のプロット（`HeadlessRenderer.Render(PlotSpec)`、640 × 360、1e5 点の 2 レイヤー: 等間隔の X と NaN の欠けのある `float` の Y、保存された X と破線の `double` の Y）。同じテストが、手で組んだ `M4Batch` と `RenderList` の画素と一致することも確かめる（§10 の G1 の行）。(4) 行 G2 の位置のスケール（640 × 360、1e5 点: 1970 年起点の ns で 1 µs 刻みの `Column<long>` の X を `Scale.Time(TimeUnit.Nanoseconds)` で、0.1〜約 1,000 の `float` の Y を NaN の欠けつきで `Scale.Log()` で、`Golden/plot-scales.png`）。画素の正しさは §10 の G2 の行の手で組んだ記録との比較が見る。(5) 行 T1 のテキスト（640 × 360、偽の `ITextBackend` で: 横 3 通り × 縦 4 通りの揃え、回転 3 通り、2 行と 3 行の束、`Golden/text.png`）。DirectWrite の画素は OS のフォントと版に依るので、基準に入れない（§5.6、不変条件 11 の例外）。(6) 行 G3 のガイドのライトテーマ（640 × 360、偽の `ITextBackend`、倍率 1、1e5 点の 2 レイヤー: ns の time の x とタイトル、nice の linear の y とタイトル、破線のレイヤーを含む 2 つのラベルの凡例、プロットのタイトル、`Theme.Light`、`Golden/guides-light.png`）。(7) 行 G3 のガイドのダークテーマ（640 × 360、偽の `ITextBackend`、倍率 1.5、log の y を nice で、sqrt の x、`Theme.Dark`、`Golden/guides-dark.png`）。行 G3 から、(3) と (4) は §4.8 のガイドのないテーマで描き、基準は変わらない。(8) 行 G4 の塗りの Geom（640 × 360、偽の `ITextBackend`、`Theme.Light`、100 点の X に、`Baseline` 0 と縁つきの area、band、20 本の bar、4 つの rect）、`Golden/geoms-fill.png`。(9) 行 G4 の線の Geom（同じ大きさで、3 つの `Mode` の step、縦と横の rule、segment、端つきの errorbar）、`Golden/geoms-line.png`。(10) 行 R4 の線の結合と端（640 × 360、`RenderList` で直接: 3 つの結合 × 3 つの端の太さ 12 の折れ線の格子、`MiterLimit` の前後の鋭い角、2・4・6・8 区間の平らな端の破線の見本（四角の端は太さより狭い隙間を埋めるので、見本には使わない）、半透明の自分と重なる折れ線、傾き 1/5 付近の太さ 1 のマイターの直線）、`Golden/lines-joins.png`。(11) 行 G10 の flip（640 × 360、偽の `ITextBackend`、`Theme.Light`、軸とタイトルつきで、flip した線・area・bar・縦と横の rule・端つきの errorbar）、`Golden/coord-flip.png`。(12) 行 G11 の polar（640 × 360、偽の `ITextBackend`、`Theme.Light`、軸とタイトルつき）の 2 枚: theta = x の線・area・bar（バラ図）と、theta = y の bar（ドーナツ、`InnerRadius` 0.4）、`Golden/coord-polar.png` と `Golden/coord-polar-donut.png`。大きなデータの道（4W を超える要素）は、§10 の G4 の行の記録の比べ方で見る。ゴールデン画像の役目は、記録から readback までの経路全体が知らないうちに変わったのを見つけることである。行 G7a で線と塗りの既定の色がパレットの色になるが、場面 (1)〜(12) の層はどれも色を指定している（(1)・(2)・(5)・(10) は `RenderList` に直接描き、(3)・(4)・(6)・(7)・(8)・(9)・(11)・(12) の層は `.Color` か `.Fill` を持つ）ので、どの基準も変わらない。行 G7a の実装の PR は、基準が変わらないことを確かめる。色を指定しない層は `GuideRenderTests.AxisLines_StayOffThePanel` の線だけで、これは基準の画像と比べない。(13) 行 G7b のカテゴリの x の bar（640 × 360、偽の `ITextBackend`、`Theme.Light`、軸とタイトルつき）: 12 カテゴリの bar で、1 カテゴリに複数の行と負の値を含み、ラベルが重なって k 個おきに間引かれる幅、`Golden/categorical-bar.png`。行 G7b は場面 (1)〜(12) の基準を変えない（カテゴリの列を使う場面がない）。(14) 行 G7c のカテゴリで分けた層（640 × 360、偽の `ITextBackend`、`Theme.Light`、軸とタイトルつき）: 3 カテゴリが行ごとに混ざった線（集める道）と、カテゴリの順に並んだ bar（区間の道）、ordinal のスケールのタイトルとカテゴリ名の凡例、`Golden/color-categorical.png`。(15) 行 G7c の連続の色（同じ大きさ）: viridis の sequential で色を付けた rect の格子と、タイトルつきのカラーバー、`Golden/color-continuous.png`。行 G7c は場面 (1)〜(13) の基準を変えない（色のチャネルを使う場面がなく、凡例は色の項がなければ今のまま）。行 G3b は場面 (13) の基準を変える: 最初のラベル "Category 01" が F の左端を 0.6 画素越えているので、F の左端にそろう（今の場面のテストに一時的な検査を入れて数えた。ほかの場面のラベルは F を越えない）。Issue #190 で、band の軸の目盛り・ラベル・グリッドが 1 カテゴリ左にずれていた（目盛りの画素を domain の原点を引かずに求めていた）のを直し、場面 (13) の基準を書き直した。目盛りは棒の真ん中に移り、最初のラベルは F を越えなくなった。(16) 行 G8 の text（640 × 360、偽の `ITextBackend`、`Theme.Light`、軸とタイトルつき）: 6 カテゴリの x の bar に、棒の上に値の数のラベル（`Bottom`、上へ 4 DIP ずらし、書式 "N0"）と、棒の中に `Clockwise90` で回したカテゴリ名のラベル（`ColorBy` でカテゴリの色、y は棒の高さの半分の列）、`Golden/text-labels.png`。y の domain は `WithDomain(0, 最大の値 · 1.2)` で上に余裕を取り、一番高い棒の値のラベルもパネルの中に描く（domain はラベルの箱を入れないので、余裕がないと基準点がパネルの上端に来て、ラベルが切れる。PR #185 のレビュー）。行 G8 は場面 (1)〜(15) の基準を変えない（text の層を持つ場面がなく、整形のキャッシュの上限は記録を変えない）。(17) 行 G9 の数のラスタの拡大（640 × 360、偽の `ITextBackend`、`Theme.Light`、軸とタイトルつき）: 40 × 24 の `float` のラスタ（sin · cos の値と、NaN の小さな矩形）を viridis の sequential で、`Nearest` で拡大し、カラーバーつき、`Golden/image-nearest.png`。(18) 同じラスタを `Bilinear` と `Origin` の `Lower`、裏返した x の `Extent` で、`Golden/image-bilinear.png`。(19) RGBA の画像（64 × 48 の色の格子と、アルファが 0・128・255 の帯）を、塗りの矩形の上に `Opacity` 0.8 で、`Golden/image-rgba.png`。縮小（ミップマップの段）は、場面でなく §10 の G9 の行の CPU の基準で見る。行 G9 は場面 (1)〜(16) の基準を変えない（image の層を持つ場面がない）。(20) 行 G5a の積み上げた bar（640 × 360、偽の `ITextBackend`、`Theme.Light`、軸とタイトルつき）: 6 カテゴリの x を 3 色で積み、負の値の段と、ある色の値がないカテゴリを含む、`Golden/position-stack.png`。(21) 積み上げた area: 3 系列の x をずらし（1 系列は範囲が短い）、1 系列が 0 をまたぐ、`Golden/position-area.png`。(22) 並べた bar と errorbar: 5 カテゴリ × 3 色の bar を `Dodge(0.1)` で、同じセルの errorbar と、ある色の値がないカテゴリの空いた場所、`Golden/position-dodge.png`。(23) `Fill` の bar を flip で（横の 100 % の積み上げ）、`Golden/position-fill-flip.png`。(24) 積み上げた bar を polar で（積んだ扇形）、`Golden/position-polar.png`。場面 (14) は分けた bar を持つが、どの x にも 1 色の行しかないので、既定の積み上げでも画像は変わらない（行 G5a の実装で基準と比べて確かめる）。(25) 行 G5b の積んだヒストグラム（640 × 360、偽の `ITextBackend`、`Theme.Light`、軸とタイトルつき）: シードつきの 3 群（正規分布に近い値、群ごとに平均をずらす）を既定の区切りで、`Golden/stat-histogram.png`。(26) 密度のヒストグラムを log の x で（対数正規分布に近い値）、`Golden/stat-histogram-log.png`。(27) count の bar を色の 3 群で積む（6 カテゴリ、ある群のないカテゴリ）、`Golden/stat-count.png`。(28) summary の平均の bar と、四分位の範囲の errorbar を重ねる（6 カテゴリ）、`Golden/stat-summary.png`。(29) time の x のヒストグラム（2 年の日時、月の区切り）、`Golden/stat-histogram-time.png`。(30) 行 G5c の density の線（640 × 360、偽の `ITextBackend`、`Theme.Light`、軸とタイトルつき）: シードつきの 3 群（山の位置と広がりが違う、1 群は 2 つの山）を既定の帯域幅で、群ごとの線、`Golden/stat-density.png`。(31) 積んだ density の area（同じ 3 群を `Count` で積む）、`Golden/stat-density-stack.png`。(32) smooth の線: ノイズのある 2 系列の生の線（灰色）に、窓の移動平均の線を重ね、1 系列に x の欠け（行のない窓で線が切れる）を含む、`Golden/stat-smooth.png`。(33) bin 2D: 2 つの値の相関のある 2 群の混ざり（シードつき）を 40 × 30 の区切りで、viridis のカラーバーつき、`Golden/stat-bin2d.png`。行 G5c は場面 (1)〜(29) の基準を変えない（3 つの Stat を使う場面がなく、`StatOutput` の改名は描く値を変えない）。(34) 行 G6a の二次軸（640 × 360、偽の `ITextBackend`、`Theme.Light`、軸とタイトルと凡例つき）: 左の y に温度の線、右の y（`ScaleY2`）に湿度の bar、上の x に変換の軸（x は秒の `UniformColumn` で、軸は分の値、x / 60）、`Golden/axes-secondary.png`。(35) 上と右に置いた主の軸と、右の軸の変換の軸を左に（`WithAxisSide` で主の y を右へ、変換の軸は左）、flip で、`Golden/axes-sides-flip.png`。行 G6a は場面 (1)〜(33) の基準を変えない（既定の置き場所は今の下と左で、帯と描く順は変わらない）。(36) 行 G6b の wrap（640 × 360、偽の `ITextBackend`、`Theme.Light`、軸とタイトルと凡例つき）: 5 地域の線（色で 2 つの系列に分ける）を `Fixed` で、`n2mfrow` の 2 行 3 列、欠けた最後の行の上のパネルに x の軸、`Golden/facet-wrap.png`。(37) grid: 2 年 × 3 店のヒストグラムを `FreeY` で、行の見出しを右に回し、空のセルを 1 つ含む、`Golden/facet-grid.png`。行 G6b は場面 (1)〜(35) の基準を変えない（ファセットのない仕様は 1 つのパネルのまま）。(38) 行 G6c の concat（640 × 360、偽の `ITextBackend`、図の `Theme.Light`、図のタイトルつき）: 線・bar・ヒストグラムの 3 つのプロット（それぞれ軸とタイトルつき、線は凡例つき）を `Columns` 2 で並べ、最後の行は 1 つ、`Golden/figure-concat.png`。(39) grid（同じ大きさ）: 2 行 3 列に、上の段を 2 列にまたぐ線のプロット、上の段の右に 2 地域の wrap のファセットのプロット、下の段に `Theme.Dark` のヒストグラムのプロットと detail の線のプロットを置き（§4.9 の例と同じ形）、下の段の右に空のセルを 1 つ含む、`Golden/figure-grid.png`。行 G6c は場面 (1)〜(37) の基準を変えない（`Render(PlotSpec)` は今のまま）。(40) 行 I1a の矩形ズーム（640 × 360、偽の `ITextBackend`、`Theme.Light`）: シードつきの 400 点の線（軸のタイトルとタイトルつき）を `PlotEngine` で描き、右ボタンを (200, 100) で押して (420, 230) まで動かした途中のフレーム。前景の 15 % の塗りと 1 DIP の線の枠がデータと軸の上に乗る、`Golden/interaction-rectangle.png`。行 I1a は場面 (1)〜(39) の基準を変えない。行 R3a の 1 本目は、(41) 点の 3 つの形（6 DIP の不透明な円、9 DIP で不透明度 0.4 の正方形、10 DIP の十字、カテゴリで分けた 7 DIP の円と凡例。シードつきの 240 点）、`Golden/points.png`、(42) 数の列の色の点を flip で描く（8 DIP、不透明度 0.8、Viridis、カラーバー）、`Golden/points-color-flip.png`、(43) polar の点（らせんの 60 点、6 DIP の正方形）、`Golden/points-polar.png` を足す。場面 (1)〜(40) の基準は変えない。行 R3a の 2 本目は、(44) 索引の道の点（2 つのカテゴリに分けた 200,000 点、2 DIP、不透明度 0.12）、`Golden/points-indexed.png` を足した。行 R3f は、(45) 6 つの形を直径 4・9・24 DIP で、不透明と不透明度 0.5 で並べた点、`Golden/points-shapes.png`、(46) `SizeBy` と `ShapeBy` と同じ列の `ColorBy` の散布と、形と大きさの凡例、`Golden/points-size-shape.png`、(47) その flip、`Golden/points-size-shape-flip.png`、(48) 索引の道の `ShapeBy`（3 つの形に分けた 150,000 点）、`Golden/points-indexed-shapes.png`、(49) 注釈の 6 つの形のマーカー、`Golden/annotation-markers.png` を足す。場面 (1)〜(44) の基準は変えない（注釈のマーカーを含む場面はない）。行 R3b1（Issue #464）は、(50) 一様な 1e7 点の密度の全体表示（`Log`、層の色）、`Golden/density-uniform.png`、(51) 2 つの塊と疎な所のある 1e7 点の密度（祖先のタイルで描く疎な四分の一を含む）、`Golden/density-clustered.png`、(52) その viridis の写像、`Golden/density-viridis.png`、(53) 3 つのカテゴリに分けた層の密度、`Golden/density-split.png`、(54) 索引が粗い間の粗い密度（`Auto`）、`Golden/density-coarse.png` を足す。場面 (1)〜(49) の基準は変えない（画像の印を足しても、今の画像は 0 を描く）。行 R3c は、(55) 索引の道の生の点の強調（640 × 360、偽の `ITextBackend`、`Theme.Light`。シードつきの一様な 200,000 点、2 DIP、不透明度 0.6 の 1 つの層に、パネルの中ほどの矩形の選択。選んだ点はそのまま、選ばない点は不透明度が 0.2 倍で、範囲の塗りが重なる）、`Golden/points-selection.png`、(56) 密度で描いた層（`Draw` が `Density`、同じ大きさと条件で、2 つの塊を持つシードつきの 300,000 点。20 万点は密度の分割の 262,144 より少なく、根のセルがタイルを持たずに平らな塗りになり、画素ごとのタイルの切り抜きを確かめられない。画像 (53) と同じ数にする。Issue #525 の決定 6）の投げ縄の選択（5 つの頂点の多角形。領域の中の密度はそのまま、外は不透明度が 0.2 倍で、多角形の塗りが重なる）、`Golden/density-selection.png` を足す。番号は行 R3b1 の (50)〜(54) の後である。場面 (1)〜(54) の基準は変えない（選択のない仕様の描き方は変わらない）
- **CI**: Windows の回は、ゴールデン画像のテストが書いた `golden-output/`（テストの実行のフォルダの下）を artifact として上げる

## 11. 不変条件

1. `HyperPlot.Core` は描画のバックエンドもホストも参照しない
2. フレームの経路は、データの点数に比例する走査をしない。1 フレームに GPU へ送る量は画素数と系列数で抑えられる。行 G4 の segment と rect は、要素の総数が 131,072 以下のときだけ毎フレームすべてを走査する（走査は定数で抑えられる。超えれば例外である。行 R3e3 から、超えた層は画面内の要素の数を索引で数えた上限で、画面内の要素か密度を描く。polar のパネルは例外のまま。行 R3e5 から、131,072 以下でも、塗る画素と記録の時間が 1 フレームを超える層は密度を描く。§5.5.3）。行 R3e4 の数の色の rule と errorbar が要素ごとに描くのも、見える要素が 131,072 以下（カテゴリの x では行の総数が 131,072 以下）のときだけである。polar のパネルの数の色の rule と errorbar は、部品を放射線か円の弧として 1 要素 24 B で記録するので、送る量は要素の数で抑えられる（131,072 要素で 3,145,728 B（3.0 MiB）、Issue #810 の決定 8）。polar の segment は、定数の色も数の色も、segment ごとに両端の角度と半径（24 B か 20 B）を送り、シェーダが弦を作るので、送る量は要素の数で抑えられる。弦の四角の数だけが要素に比例する（§5.3 の「らせんの segment」、Issue #810 の決定 11・15、Issue #816）。行 R3a の point が毎フレーム写すのは、行の数が 131,072 以下の層の点だけである。行 K1 の 3D の point と line も、毎フレーム写すのは行の数が 131,072 以下の層だけで、超える層は行 K2・K3 まで例外である（§13.2 の「行 K1」）。索引の道は点を写さない。常駐のための読み出しは、1 フレーム 4 MB（`FrameUpload`）までである（行 R3d2 のエンコードのページも、この 4 MB に入る）。毎フレーム引く葉と、作るセルの表は、索引の表の行の数（1e7 点で最大 50,000）で抑えられ、点の数に比例しない。1e9 点（表は最大 500 万行）のために、行 R3b2 から、セルの数に、層の合計で 131,072 個の上限を置く（§5.5.2 の「行 R3b2 の重なりと予算」）。セルの表は `FrameUpload` に数えないので、1 つの層の 1 フレームの送りは、多くても `FrameUpload` の 4,194,304 B（4 MiB）＋ セルの表の 3,145,728 B（131,072 × 24 B、3.0 MiB）= 7,340,032 B（7.0 MiB）である。層が複数あれば、セルの表は層ごとに足される。試作で測った 1e9 点の常駐のセルは 65,536〜66,856 個（66,856 個は試作のデータの種 1 の塊の値で、製品の計測の種の塊では 67,991 個。同じ索引で種 1 のデータを数えると 66,856 個になる。Issue #613）で、セルの表は 1 フレーム 1,572,864〜1,604,544 B（1.5 MiB）だった。行 R3b2 から、写しを読むのはワーカーで、フレームのスレッドは読み終えたページを 4 MB まで送るだけである。予算が満ちたフレームの仕事は、見えるページの数に比例させない（追い出せる場所がないと分かったフレームでは、残りの求めに場所を探さない）。3D のメッシュ（行 K5）は、ズームとパンで軸ごとの倍率が変わっても頂点を送り直さない。線形の軸では、法線の逆転置を頂点シェーダが定数の対角の逆数で掛ける（§13.5、Issue #490 の 2026-11-14 の決定 7）。log など線形でない軸の上のメッシュの法線は行 K0d の残りである。3D の線（行 K3）は例外で、1 回の取り出しの頂点の数は画面上の誤差 1 画素で決まり、画素の数で抑えられない（オービットで約 36 万〜38 万、x だけの拡大で最大約 450 万。§13.4）。その上限の値は、行 K3 で取り出した線を GPU で描く時間を測って決める（Issue #488 の決定 11）
3. 定常状態のフレームの経路は、マネージドのアロケーションをしない。定常状態は、§8.5 の温まったフレーム（構造の上限が分かるできごとが済み、描くビューとラベルを前に 1 度描いたフレーム。送りが届いたかによらない）である。構造の大きさは 3 つの決まりに従う（Issue #711 の決定、2026-12-05、§8.5）。1 つめ、フレームの経路の構造は、それぞれ上限を名で挙げ、上限が分かったときにその大きさを取る（点のページの場所の表、ページの辞書、バックエンドのページの配列、キャッシュのプールの配列、文字のキャッシュの `HashSet` は 8,192 項目の大きさで作る）。2 つめ、記録は送りが届いたかによらない（生の点のページ、密度の面、ラスタのタイルのどれも、まだ届いていないものの記録を作る）。3 つめ、上限が大きすぎて先に取れない構造は、1 つあたりの大きさと一緒に名を挙げる（文字のキャッシュの項目は 1 つ 568 B、上限 8,192 個で、先に取らない）。温まる前のフレームが確保してよいのは、1 つめのできごとで取る大きさと、3 つめで名を挙げた初めての費用だけである。ランタイムがプロセスで 1 回だけ行う初期化の確保（NativeAOT で `Lock` を初めて待つときの 56 バイト）は除き、その出どころを記録に書く（要件 P-9、`.cursor/rules/bench.mdc`、オーナーの判断 PR #63）。行 G3 から行 I1c の前までの例外: 新しい目盛りの値が出るとき、そのラベルの `string` と整形の結果を確保する（§4.6 の「確保」。同じ仕様の描き直しと、すでに描いた domain に戻る描き直しは確保しない）。行 I1c からは、新しいラベルでも確保しない（目盛りの書式は既定も利用者のものも span に書く、§4.6）。行 W1a からの例外: WPF のホストの 1 フレームで WPF の API（`D3DImage.Lock`・`SetBackBuffer`、`WriteableBitmap.Lock`）が中で確保する分と、WPF のスレッドでエンジンが待つ間に走る WPF の処理の分（§7.2 の「確保」、オーナーの決定 2026-11-07）
4. 派生のデータ（統計・LOD・タイル・Stat の結果）は元の列の版を持つ。古い版の結果を描くときは、それを「暫定」として扱い、ホストへ通知する。3D の線を、回している間に古い視点の取り出しの結果で描くときも、暫定として扱って通知する（§13.4、Issue #488 の決定 8）
5. M4 の間引きは、各画素列の first・min・max・last を誤差なしで保つ。点の位置と値は元の要素のものである
6. スケールの空間の値は CPU では `long` の原点と `double` の差の組で扱う（§3.6、行 D2）。domain とビュー範囲の幅（上端の差 − 下端の差）は `double` で有限である（§4.8 の「範囲の幅」、Issue #403）。GPU には原点からの差の float32 を送る。行 R3a の常駐の点だけは、四分木のセルの中の位置を 32 ビットの整数で送り、シェーダが整数のまま差を引く（§5.5.2 の「GPU での写し方と精度」、Issue #431 の決定 30）
7. UI のスレッドは、ワーカーと GPU の完了を待たない。GPU の完了には、ドライバが送り（`Flush`）の中で CPU を待たせることも含む。GPU が詰まると、参照機のドライバは、およそ 64 回先の送りで待たせた（Issue #677 の Result。§5.3 の「GPU の先行」）。行 R3b4 の Issue #677 の実装から、tick の印を渡した `PlotEngine.RenderFrame`（表示のホスト。行 R3b4、§8.4）は、終わっていないいちばん外のフレームが 2 つ以上あれば、その tick を描かずに飛ばし、この待ちに入らない（§7.1 の「tick を飛ばす」）。まだフレームを描いていないエンジンの最初のフレームは飛ばさず、そのフレームが待ちうる（§9 の「GPU の先行」の数）。UI のスレッドで描くホストは印を渡す。例外は 5 つで、ヘッドレス描画の readback を明示的に求めた場合、ピラミッド・空間タイル索引・ワーカーのプールの `Dispose` が処理中の仕事（ピラミッドはチャンク 1 つ分の構築、索引は多くても 8 つの単位か単位に分けない 1 つの仕事。行 R3b2 から、プールの `Dispose` は、ワーカー 1 本につき 1 ページの読みも待つ。読みの途中で呼んだ `Dispose` は 0.68〜1.00 ms で戻り、冷えた 1 ページの読みは最大 19.09 ms だった（Issue #603、§5.5.2 の「待ち」）。索引の `Dispose` と計画は読みを待たない。§5.5.2）を待つ場合（§8.1）、フレームの中で画素数で抑えた仕事（系列ごとの M4）の fork-join を待つ場合（§8.1）、1 tick の送りがドライバの上限に届いて、その tick の `Flush` が待つ場合（参照機では、1 tick に描くビューが WPF で約 31、ホストを介さないエンジンで約 63 を超えるとき。待つのは、上限を超えた送りを GPU が終えるまでである。AMD と Intel の GPU では上限を測っていない。§5.3 の「GPU の先行」の「残る待ち」）、tick の印を渡さない `RenderFrame` が、GPU が詰まったときにフレームを閉じる `Flush` の中で待つ場合（表示の tick を持たない使い手: 入力の台本、ベンチの場面、印を渡さないアプリ。飛ばすと同じ入力から同じ画素が出なくなるので飛ばさない。不変条件 11、行 R3b4、§8.4 の「飛ばすもの」、Issue #710 の 2026-12-05 の 3 回目の決定 4 の (b)）。`PlotEngine.RenderFrame` の待ちは、フレームの中の待ちを行 W1b1、層を作る段の待ちを行 W1b2、ラスタのミップマップの更新の待ちを行 W1b3 でなくした（§4.8・§7.1）
8. 時刻は `TimeProvider` からだけ取る
9. `src/` のコードはリフレクションと実行時のコード生成を使わない
10. GPU の資源は、Core の状態（常駐キャッシュの記述子）から作り直せる
11. 同じ入力（データ・仕様・入力の列・時刻）から、WARP 上で同じ画素が出る。例外は DirectWrite で描いたテキストの画素で、OS のフォントと DirectWrite の版に依る（§5.6、行 T1）。テキストの画素の比較は、偽の `ITextBackend` の場面で行う（§10 の T1 の行）。3D の線のフレームの外の取り出し（§13.4）は、対話のフレームでは取り出しの速さで描く線が変わるので、ヘッドレスの描画と入力の再生は今の視点の取り出しを待ってから描く（Issue #488 の決定 9）。tick を飛ばすのは、tick の印を渡した `RenderFrame` だけで、飛ばすかは GPU の進みで決まる。入力の再生（`InputScript`）とヘッドレスの描画は印を渡さず、飛ばさないので、呼んだら必ず描く（行 R3b4、§8.4 の「飛ばすもの」）。行 R3b5 の GPU のクロックを追う比も、印を渡した `RenderFrame` のフレームだけが育てて掛け、印のない `RenderFrame` と `HeadlessRenderer` は比を 1 とする（§5.5.2 の「クロックを追う比」、Issue #759 の決定 10）。試しに戻すことと次に試すまでの間（同じ Issue の決定 18）も、印を渡した `RenderFrame` のフレームだけのもので、印のない使い手は試す時間に入らず、間も見ない
12. 座標系・ビュー・描画 IR・ヒットテスト・空間索引の公開の契約は、引数と戻り値を抽象（`PanelView`、4×4 の変換、画面の位置とビュー）で表す。2 次元を前提にした型（x と y だけの範囲・3×3 の行列など）を契約の引数や戻り値にしない。2D の範囲はその抽象の 1 つの種類（§6.2）として持ってよい。3D（§13）は、契約を変えずに種類を足して入れる。例外は 2 つ。1 つめは、行 G4 の `IGeom` の口（`GeomFrame`・`GeomRanges`）で、x と y の成分ごとのメソッドである。3D では z の成分のメソッドを sealed class に足して広げる（§4.1、PR #121 のレビュー）。2 つめは、行 I2a の `SeriesHit` の x と y の欄で、確保しない構造体のまま値を読めるようにするためである。3D では z の欄を足す（§6.3、Issue #337 の決定 11。行 K1 の `SeriesHit.Z`）。行 K1 は、4×4 の変換を `Transform3D`、3D のビューを `PanelView3D` として足し、契約を変えない（§13.2 の「行 K1」） 選択（§6.4、行 I3a）も、ビューと同じく抽象の `Selection` と 2D の `Selection2D` で表し、例外にしない（Issue #364 の決定 14）。計測（§6.5、行 I4b）も、選択と同じく抽象の `Measurement` と 2D の `Measurement2D` で表し、例外にしない（Issue #390 の決定 7）。注釈（§4.1、行 I4a）は仕様のモデルで、この不変条件の契約ではない（層の X と Y のチャネルと同じ。§6.5 の「注釈」、Issue #382）。行 C3a・C3b の空間タイル索引の型（§3.4）は internal で、この不変条件の公開の契約ではない。公開するときは、2 次元の `SpatialRect` を抽象に合わせる（Issue #401 の決定 1。行 R3a では公開しない）。

## 12. 対象外

要件定義書 §7 のとおり。地図、Web 出力、PDF / SVG の出力、印刷、ファイル形式の網羅は扱わない。macOS / Linux のバックエンドは、v1 の後の行で扱う。

## 13. 3D

要件定義書 §4.6 の 3D は v1 に入れ、行 K1〜K7 で作った後に公開する（行 V1。オーナーの決定、2026-12-22、Issue #509 の決定 33）。2D の行は、3D を足しても公開 API が壊れないための契約を先に持つ（§3.4・§4.4・§5.1・§5.2・§6.2・§6.3、不変条件 12）。本章は方針で、詳細は 3D の設計の行（ロードマップ K0a〜K0e）で決める。行 K0 は 5 つに分けた（Issue #470 の決定 2）: K0a は共通の部分（座標系、GPU に送る位置の精度、深度の契約、カメラ、ビュー、性能の仮説）と八分木、K0b は線の単純化、K0c は面の LOD、K0d は半透明とメッシュ、K0e はボリュームを決める。実装の行 K1〜K6 は、それぞれ対応する設計の行の後に置く（K1・K2 は K0a、K3 は K0b、K4 は K0c、K5 は K0d、K6 は K0e）。行 K1 の公開の型・深度のコマンド・軸の箱・操作は、行 K1 の設計の Issue #509 で決めた（§13.2 の「行 K1」、§13.8）。性能の目標（要件 §5 の P-11〜P-14 と、まだ値のない場面）は、各行の試作の計測で確定する（Issue #470 の決定 4）。

### 13.1 v1 の行で守ること

| v1 の行 | 3D のために守ること |
| --- | --- |
| C3a（空間タイル索引） | 量子化・符号・数え上げ・表・写しへの書き込みの部品が次元の数 D を引数に取り、D = 3 を試験する（§3.4、§10） |
| R1・R2（D3D11・線分） | `IGpuBackend` の資源の種類が、描画先に深度のテクスチャを付けられる形である。2D のコマンドの記録は 2 成分で、深度の欄を持たない（深度はいつも「なし」、§5.1、Issue #470 の決定 5）。深度のモードを持つ 3 成分のコマンドと記録は行 K1 で足す。2D のシェーダは 2 成分・深度なしだけである。`Float32` の描画先と 3 成分のパイプラインは行 K1b が足した（§5.3 の「深度」と「3 成分のコマンド」） |
| G1（仕様モデル） | 仕様の型を init のプロパティで持ち、エンコーディングのチャネル（`z` を含む）を後から足しても既存のコードが壊れない（§4.1） |
| G4（Geom 一式） | 座標系の 4×4 の変換の形（倍精度の因子と原点）を Core の internal の型として作り、CPU の写し方が使う（§4.4）。座標系の公開の仕様 `CoordSpec` は G10、4×4 の変換の公開の契約と GPU で行列を当てる `SetTransform` は、行 K1 で作る（Issue #76、#120、#136、#431 の決定 11） |
| G10（座標系の flip） | 公開の仕様 `CoordSpec` を作り、変換は internal のまま（§4.4）。4×4 の変換の公開の契約は、行 K1 の `SetTransform` と一緒に出す（Issue #431 の決定 11）。`GeomFrame.Map` は描画先の点を返す 2D の画面の口で、3D は z の口を足す（不変条件 12 の例外の `GeomFrame` と同じ扱い、Issue #136） |
| G11（座標系の polar） | 公開の仕様 `PolarCoordSpec` を作り、伸ばした空間から描画先への写しは internal のまま（§4.4）。`DrawSectors` は `DrawColumns` と同じ 2D の塗りの命令で、深度はいつも「なし」である。3D で要るなら、深度のモードを持つ 3 成分のコマンドとして足す（§5.1 の「3D への備え」）。`GeomFrame.Polar` は `Flipped` と同じ 2D の画面の口で、不変条件 12 の例外の `GeomFrame` と同じ扱い（Issue #145） |
| I1・I2a（ビューとヒットテスト） | ビューが `PanelView` の抽象で、ヒットテストが画面の位置とビューを受け取る（§6.2・§6.3）。行 K1 が 3D の種類 `PanelView3D` と、`ViewChange.TryGet3D`、`ViewProposal.TryGet3D`・`Set3D`、`SeriesHit.Z` を足す（§13.2 の「行 K1」） |

### 13.2 座標系とカメラ

- **仕様の形**（Issue #470 の決定 3）: 3D の cartesian は `CoordSpec` の新しい種類にし、`PlotSpec` に z のスケール、層に Z チャネルを足す（§4.4 の「同じ契約で変換を返す」、§13.1 の G1 の行）。3D のための別の仕様の型は作らない
  - **2D の機能との組**（Issue #470 の決定 13）: 3D の cartesian は、ファセットと、要件 G-6 のすべての軸の種類（カテゴリの band も。要件 K-1）を受ける。flip、polar、二次軸、identity 以外のすべての Position（dodge・stack・fill。Issue #470 の決定 15）、identity 以外の Stat は、仕様の検査で例外にする。3D で意味が定まらないか、3D の Geom の要件にないためである
- 3D の cartesian は、透視と正射影の変換を返す
- **GPU に送る位置**（Issue #470 の決定 12）: 点は、八分木の節点（セル）の基準からの 32 ビットの整数を x・y・z で送る（写しは 1 点 16 B。行 K0a の試作で測った、§13.3）。軸ごとに、ビューの範囲の下端を節点の中に留めた基準の目盛りを毎フレーム求め、点の整数との差を整数のまま引いてから `float32` にし、その差を節点の倍率で箱の座標にしてから透視の変換に入れる（行 R3a の §5.5.2「GPU での写し方と精度」の基準の目盛り a と同じ。PR #476 のレビュー）。画面の中の点は基準から 1 画面の分しか離れないので、`float32` の丸めは小さく済む。基準を節点の角に固定すると、差が節点の広がりの大きさになり、行 R3a で退けた「セルの角からの `float32` の差」と同じく、1 つの軸だけを深く拡大すると崩れる。行 R3a の常駐の点（セルの中の整数）を 3 軸に広げた形である。3D のズームとパンも軸ごとの範囲を変える（§13.8）ので、カメラの原点からの float32 の差では、軸ごとに拡大の度合いが違う画面で位置が崩れる（§3.6）
- 軸の箱: 各軸の目盛りは §4.6 と同じ選び方で決める。ラベルは箱の手前側の辺に置き、投影した位置を CPU で求めてオーバーレイの層に描く（文字は常に画面を向く）。面・辺の選び方と描く順は、下の「行 K1」の「軸の箱」

#### 行 K1（Issue #509）

行 K1 は、3D の座標系・カメラ・軸の箱・3D の操作と、線分と点のパイプラインの深度と 3 成分の位置、4×4 の変換の公開の契約と `RenderList.SetTransform` を作る。Grill の決定は Issue #509 の決定 1〜8 で、試作で決める値は spike の Issue #513 で決めた（線と印の深度の書き方、ADR 0004）。

- **小さい道で point と line の Z を出す**（決定 1）: 3D の cartesian の point と line の層は、行の数が 131,072 以下なら、CPU が倍精度で写して、下の公開の 3 成分のコマンドで描く（行 R3a の CPU の道と同じ形、§5.5.2）。131,072 行を超える層は、仕様の検査で `ArgumentException` にする。大きな point の層は行 K2（八分木、§13.3）、大きな line の層は行 K3（§13.4）で描けるようにし、それまでは例外である（`.cursor/rules/scope.mdc` の「行の名指す分割」）。これで、`SetTransform`、深度、軸の箱、操作、ヒットテストを、K2 と K3 の前に実データで試せる。毎フレーム写すのは 131,072 行以下の層だけなので、不変条件 2 を守る
- **3D の仕様の部品**（Issue #470 の決定 3・13 の形を、行 K1 で公開する）:

  ```csharp
  namespace HyperPlot;                                      // Core（行 K1）

  public sealed record Cartesian3DCoordSpec : CoordSpec     // 3D の cartesian（Issue #470 の決定 3）
  {
      public Camera3D Camera { get; init; } = Camera3D.Default;   // 最初のカメラ。全体表示（§6.2 の Reset）はここへ戻す
      public (double X, double Y, double Z) BoxRatio { get; init; } = (1, 1, 1);   // 箱の辺の比（決定 35・46）
  }

  public static class Coord                                 // 行 G10 の型に足す
  {
      public static Cartesian3DCoordSpec Cartesian3D();                 // Camera3D.Default
      public static Cartesian3DCoordSpec Cartesian3D(Camera3D camera);  // 範囲の検査は Camera3D のコンストラクタ
  }

  public sealed record PlotSpec                             // 足すもの
  {
      public ScaleSpec? ScaleZ { get; init; }               // z のスケール。null なら 3D で Scale.Linear()。2D の座標系で null でなければ ArgumentException
  }

  public sealed record PointLayerSpec                       // 足すもの（LineLayerSpec も同じ）
  {
      public ColumnRef? Z { get; init; }                    // 3D の cartesian では必須。2D の座標系で null でなければ ArgumentException
  }

  public sealed class PlotBuilder                           // 足すもの
  {
      public PlotBuilder ScaleZ(ScaleSpec scale);           // null は ArgumentNullException
      public PlotBuilder Point<TX, TY, TZ>(ColumnRef<TX> x, ColumnRef<TY> y, ColumnRef<TZ> z, Action<PointBuilder>? configure = null)
          where TX : unmanaged, INumber<TX> where TY : unmanaged, INumber<TY> where TZ : unmanaged, INumber<TZ>;
      public PlotBuilder Line<TX, TY, TZ>(ColumnRef<TX> x, ColumnRef<TY> y, ColumnRef<TZ> z, Action<LineBuilder>? configure = null)
          where TX : unmanaged, INumber<TX> where TY : unmanaged, INumber<TY> where TZ : unmanaged, INumber<TZ>;
  }
  ```

  - 検査（§4.8、`ArgumentException`）: 3D の cartesian の層で `Z` が null、2D の座標系の層で `Z` が null でない。行 K1 の 3D の cartesian が受ける層は point と line だけで、ほかの Geom の層は例外にする（面は行 K4、メッシュは行 K5、ボリュームは行 K6 が自分の層を足す）。131,072 行を超える層（上の決定 1）。flip・polar・二次軸・Position・Stat の組は Issue #470 の決定 13・15 のとおり（上の「2D の機能との組」）
  - 行 K1c が断るもの（`ArgumentException`、決定 46）: 3D のスケールの `Side`（軸を置く辺はカメラが決める）と `SecondaryAxis`、`PointDraw.Density` の点の層（`Auto` は点で描く）。band のスケールは x・y・z のどれにも使え、点はカテゴリの帯の中央に置く。カテゴリの列を取るビルダーの形は、まだ `ColumnRef` で層を直に書くだけである
  - 3D の line の層は、`X` の単調性を求めず、行の順に結ぶ（3D の折れ線、要件 K-3）。M4 は使わない（§13.4）。x・y・z のどれかが有限でない行（カテゴリの列の欠け −1 を含む）は、point では描かず、line では線を切る（2D の NaN と同じ）
  - 差分（§4.8）: `Z` の参照が変われば「データ」、`ScaleZ` は `ScaleX` と同じ段。`Camera` の変化は、ビューのある軸と同じく、写像が変わらないのでビューと履歴を残し、全体表示の行き先だけを変える（§6.2 の「ビューと domain」）
- **4×4 の変換**（決定 2、決定 24 で起点を変えた）: 公開の値の型 `Transform3D` は、倍精度の 4×4 の行列、スケールの空間の起点、パネルの矩形（物理画素）を持つ。起点は軸ごとに `long` の原点 x₀ と `double` の差 δ の組で（`ViewRange` の原点と下端の差と同じ形、§3.6・§6.2）、x・y・z の 3 組である。行列は、起点からの差 (x − x₀ − δx, y − y₀ − δy, z − z₀ − δz, 1) を列のベクトルとしてクリップ空間へ写す。クリップ空間の [−1, 1] の x と y がパネルの矩形の左右と下上に当たり、z の [0, 1] が深度になる（D3D11 と同じ）。`RenderList.SetTransform(in Transform3D)` は、それより後に記録する 3 成分のコマンドに当たる。2D のコマンドには当たらない。2D の CPU の道は今の因子のまま（§4.4、Issue #124）で、この型を通らない
  - エンジンは、毎フレーム、軸ごとにビューの範囲の下端を起点にする: 原点はビューの `ViewRange` の原点（§6.2 の原点の付け直しと同じ `long`、⌊下端⌋）、差 δ はその下端の差（[0, 1)。原点を `long` に収めたときはその外、§3.6）である。点は倍精度で (x − x₀) − δ を求めてから `float` にして（`Vector3`）コマンドに渡し、行列は倍精度で組んでから `float` にして GPU に渡す（Issue #470 の決定 17 と同じ考え）
  - 精度（Issue #509 の決定 24、PR #520 のレビュー）: 画面の中の点の差は [0, ビューの幅] にあるので、`float` の丸めはビューの幅の 2^-24 以下で、1,920 画素の箱で 1e-4 画素ほどである。原点の `long` だけを引くと、差に下端の小数部 [0, 1) が残り、丸めが 2^-24 × max(1, 幅) になる（データが [0, 1] で幅 1e-4 まで拡大すると、1,920 画素の箱で約 1 画素ずれる）。差 δ を起点に入れたので、3D の拡大も 2D と同じく要件 R-6 の深さまで行ける（ズームの限界は §6.2 と同じ内部の制約）。行列の `float` の要素は、拡大の倍率（約 2 / 幅）と平行移動（−1 の近く）で、倍精度で組んでから丸めるので、クリップ空間の誤差も 2^-24 の数倍である
  - 起点の差 δ は有限ならどの値も受ける（エンジンは [0, 1) を渡す。原点を `long` に収めたときは、その外の有限な値を渡す、§3.6）
  - 行列の要素か差が有限でない、行列が 16 個でない、原点か差が 3 つでない、幅か高さが負なら、コンストラクタが例外（`ArgumentException`・`ArgumentOutOfRangeException`）。`SetTransform` を呼ぶ前の 3 成分のコマンドは、`default(Transform3D)`（行列が 0 で、パネルが空）に当たり、何も描かない。`Clear` は変換も `default` に戻す
- **3 成分のコマンド**（決定 3）: `RenderList.DrawPolyline3D` と `DrawMarkers3D` は、2D の `DrawPolyline`・`DrawMarkers` と別の記録の構造体（別のストリーム、§5.1 の「3D への備え」）に入れる。2D の記録とシェーダは変えない（Issue #470 の決定 5）。リストの中のコマンドは、2D と 3D をまたいで記録した順に描く
  - `DepthMode { None, Test, TestWrite }` は、3 成分のコマンドの引数で、既定値を置かず、呼ぶ側が毎回指定する（深度の指定を忘れても通る形にしない）。`Test` は深度を検査して書かない、`TestWrite` は検査して書く、`None` は検査も書き込みもしない
  - 線の太さ・破線・結合・端と、印の大きさと形は、2D と同じ `LineStyle`・`MarkerStyle`・`MarkerShape` で、画面の物理画素で測る（遠近で太さを変えない）。破線の位相は、投影した画面の上の長さで進める。有限でない点は、線を切り（2D と同じ）、印を描かない
  - 線の深度つきの合成と印の深度の書き方は、試作（Issue #513、ローカルのブランチ `spike/509-depth`）で比べて決めた（Issue #513 の決定 1〜5、ADR 0004）。線は、2D の 3 パスの被覆のパスを深度で検査し、3 パスの後に、画素の中心の被覆が 0.5 以上の所へ深度を書く線分のパスを足す（`postpass`）。印は、被覆が 0.5 以上の画素を混ぜて深度を書く 1 回めと、0.5 未満の縁を検査だけで混ぜる 2 回めの 2 パス（`half`）である。パスの順と状態、パスごとの費用は §5.3 の「深度」。比べた方式は、線が 7 つ（深度なし、被覆のパスだけの検査、深度のパスを前か後に足す 2 つ、線分ごとのカプセル、UAV の最小の深度で画素ごとか断片ごとに検査する 2 つ）、印が 4 つ（深度なし、四角全体、被覆のある所、被覆 0.5 以上に書く 2 パス）で、CPU の参照（1 画素 16 × 16 の標本の z-buffer）との誤差で選んだ。決定性はすべての方式で成り立った。誤差 0.5 を超える画素は、線の `postpass` が 42〜125（触れた画素の 0.03 % 以下）、印の `half` が 0〜38 だった
  - 深度のある描画先: `RenderTargetDescription.Depth` が `DepthFormat.Float32` の描画先は、深度のテクスチャ（D3D11 は 32 ビット浮動小数点）を持つ（§5.3）。`Clear` は色と一緒に深度を最も遠い値 1 にする。深度のない描画先に、`DepthMode` が `None` でない 3 成分のコマンドを持つリストを `Draw` すると `ArgumentException` にし、黙って深度なしで描かない

  ```csharp
  namespace HyperPlot.Rendering;                            // Core（行 K1）

  public enum DepthMode { None, Test, TestWrite }

  public readonly struct Transform3D : IEquatable<Transform3D>
  {
      public Transform3D(ReadOnlySpan<double> matrix, ReadOnlySpan<long> origin, ReadOnlySpan<double> offset,
          int left, int top, int width, int height);
                                                            // matrix は 16 個（行の順）、origin と offset は x・y・z の 3 個
      public double this[int row, int column] { get; }      // 0〜3。範囲の外は ArgumentOutOfRangeException
      public long OriginX { get; }
      public long OriginY { get; }
      public long OriginZ { get; }
      public double OffsetX { get; }                        // 起点の、原点からの差（ビューの下端の差、§3.6）
      public double OffsetY { get; }
      public double OffsetZ { get; }
      public int Left { get; }
      public int Top { get; }
      public int Width { get; }
      public int Height { get; }
      public static bool operator ==(Transform3D left, Transform3D right);   // Equals と同じ意味（Issue #509 の決定 31）
      public static bool operator !=(Transform3D left, Transform3D right);
  }

  public sealed class RenderList                            // 足すもの
  {
      public void SetTransform(in Transform3D transform);
      public void DrawPolyline3D(ReadOnlySpan<Vector3> points, in LineStyle style, DepthMode depth);
      public void DrawMarkers3D(ReadOnlySpan<Vector3> centers, in MarkerStyle style, DepthMode depth);
      public void DrawMarkers3D(ReadOnlySpan<Vector3> centers, ReadOnlySpan<Color> colors, ReadOnlySpan<float> sizes,
          ReadOnlySpan<MarkerShape> shapes, in MarkerStyle style, DepthMode depth);   // 空の span は style の値（2D と同じ）
  }
  ```

  名前のない `DepthMode` は `ArgumentOutOfRangeException`。ほかの引数の検査は 2D の同じ名前のコマンドと同じである

  WPF のアプリが `System.Windows.Media.Media3D` と `HyperPlot.Rendering` を両方 `using` すると、`Transform3D` は 2 つの型の名前になり、CS0104 になる（PR #520 のスクラッチのコンパイルで確かめた。Issue #509 の決定 32）。そのファイルでは、別名の using（`using Transform3D = HyperPlot.Rendering.Transform3D;`）か、完全な名前 `HyperPlot.Rendering.Transform3D` で書く。別名は名前空間の取り込みより先に引かれるので、同じファイルで WPF の型も完全な名前で使える。衝突するのは両方を using するファイルだけなので、ホストに依らない名前を保ち、名前は変えない
- **ビューとカメラ**（決定 4）: 3D のパネルのビューは `PanelView3D(ViewRange X, ViewRange Y, ViewRange Z, Camera3D Camera)` で、カメラは `Camera3D(double Azimuth, double Elevation, Projection3D Projection)` である。注視点はいつも軸の箱の中心で、カメラの距離はいつも視野角から決める（Issue #470 の決定 10・16）。Makie も、正規化した箱の中心を見て、距離を `√3 / sin(角/2)` にする（`src/makielayout/blocks/axis3d.jl` 187〜212 行、v0.21.0）。注視点と距離を値に持つと、同じ見た目を範囲とカメラの 2 通りで作れるので持たない
  - 角はラジアンで、方位角は上の軸（z）のまわりに x から y へ測ったカメラの向き、仰角は xy の面からの角である。カメラは箱の中心から (cos 仰角 · cos 方位角, cos 仰角 · sin 方位角, sin 仰角) の向きにある。方位角は有限ならどの値も受け、そのまま持つ（留めない、turntable.js と同じ）。仰角は [−π/2, π/2]（両端を含む）で、外か有限でなければ `ArgumentOutOfRangeException`
  - `Projection3D` は透視（視野角、(0, π) のラジアン）か正射影である。距離は、箱の外接球（正規化した箱 [−1, 1]³ で半径 √3）が視野角に収まる d = √3 / sin(視野角 / 2) で、箱の中心から測る。視野角はパネルの幅と高さの短い方に合わせ、正射影ではパネルの短い方の半分の長さを √3 にする（Issue #509 の決定 35・36）。どちらでも外接球がパネルの短い方にちょうど収まる
  - 画面の基底（PR #520 のレビュー、Issue #509 の決定 22）: 方位角 a・仰角 e のカメラで、画面の右の向きは r = (−sin a, cos a, 0)、画面の上の向きは u = (−sin e · cos a, −sin e · sin a, cos e)、画面の奥の向きは箱の中心からカメラへの向きの逆である。上の軸を z に固定した `lookAt`（上の向きとの外積）は仰角 ±π/2 で退化するが、この式は a だけで右の向きを決めるので、上からと下からの視点（仰角 ±π/2）でも基底が決まり、仰角を ±π/2 に近づけた極限とも続く。上の視点（仰角 π/2、方位角 −π/2）では r = (1, 0, 0)・u = (0, 1, 0) で、x が右・y が上になる。前（0, −π/2）は x が右・z が上、横（0, 0）は y が右・z が上である。3D のパン（§13.8）が画面の右と上の向きを箱の座標に戻すのも、この r と u である
  - 近い面と遠い面（同じく決定 23）: 箱の外接球に接する面にする。透視では、箱の中心から d − √3 と d + √3、正射影では中心の前後 √3（正規化した箱の単位）。視野角は (0, π) の開区間なので、d − √3 = √3 (1 / sin(視野角 / 2) − 1) はいつも正である。箱の外の点で外接球の外にあるものはこの 2 つの面で切れるが、箱の外は描かない点なので（下の「箱の外の切り取り」）、箱の中の点は切れない。`D32_FLOAT` の深度の細かさは、遠い面のところで、既定の視野角 π/4（近い面 2.794、遠い面 6.258）では箱の幅の 2e-7 ほど、視野角 0.99π（近い面 2.1e-4）では箱の幅の 0.2 % ほどになる（深度 z_ndc = f (z − n) / ((f − n) z) の傾きと、1 の近くの `float` の刻み 2^-24 からの見積もり）。広い視野角で深度が粗くなるのは、手前と奥の判定だけに効き、画素の位置には効かない
  - 箱の縦横比（Issue #509 の決定 35）: 既定は立方体で、x:y:z の比を仕様で指定できる（`Cartesian3DCoordSpec.BoxRatio`、行 K1c）。比は有限の正の数 3 つで、外れた比の仕様は、描くときの検査（§4.8）で `ArgumentException` にする（polar の `InnerRadius` と同じ）。どの比でも、箱の半分の大きさ (hx, hy, hz) を、比を保って hx² + hy² + hz² = 3 になるように縮めるか伸ばす。外接球の半径がいつも √3 なので、距離と、近い面・遠い面の式は比によらない
  - クリップ空間への行列（Issue #839）: 透視の行列は、同次座標の全体を d で割った形で持つ。s = sin(視野角 / 2)、c = cos(視野角 / 2)、箱の点 p に対して、x = (c / √3) (p·r) · 短辺 / 幅、y = (c / √3) (p·u) · 短辺 / 高さ、z = (1 + s) / 2 · (1 − p·t / √3)、w = 1 − s · (p·t) / √3 である（t は箱の中心からカメラへの向き）。画素と深度は d を持つ形と同じになる。s = 0・c = 1 を入れると、そのまま正射影の行列になる。d を行列に持つ形では、視野角を 0 に近づけると d − n の引き算で深度の桁が落ちる。箱の角の深度の誤差は、倍精度で組んでも視野角 1e-9 で 6.5e-8、1e-12 で 6.4e-5、1e-14 で 1.3e-2 だった（d で割った形はどの視野角でも、倍精度で 8e-15 以下、`float` の行列で視野角 2.8 の 4.1e-6 が最大）。画素の誤差は、3,840 × 2,160 で視野角 1e-16 までのどちらの形でも、倍精度で 1e-11 以下、`float` の行列で 0.003 以下だった（30 の視点の箱の 8 つの角を、60 桁の計算と比べた。Issue #839）
  - `Camera3D.Default` は等角の視点（方位角 −π/4、仰角 atan(1/√2) ≈ 0.6155）で、視野角 π/4 の透視である
  - `ViewChange.TryGet3D(out ViewRange x, out ViewRange y, out ViewRange z, out Camera3D camera)` と `ViewProposal.TryGet3D`（同じ引数）・`Set3D(ViewRange x, ViewRange y, ViewRange z, Camera3D camera)` は確保しない。3D のパネルでは `TryGet2D` が偽、2D のパネルでは `TryGet3D` が偽を返す（行 I1a は 2D だけで、いつも真だった）。`Set2D` を 3D の提案に、`Set3D` を 2D の提案に呼ぶと `InvalidOperationException` にする。`AutoRangeY` は 2D の提案だけに当たり、3D では何もしない

  ```csharp
  namespace HyperPlot.Interaction;                          // Core（行 K1）

  public sealed record PanelView3D(ViewRange X, ViewRange Y, ViewRange Z, Camera3D Camera) : PanelView;

  namespace HyperPlot;                                      // 仕様にも書くので HyperPlot に置く

  public readonly record struct Camera3D
  {
      public Camera3D(double azimuth, double elevation, Projection3D projection);
      public double Azimuth { get; }
      public double Elevation { get; }
      public Projection3D Projection { get; }
      public static Camera3D Default { get; }
  }

  public readonly record struct Projection3D
  {
      public static Projection3D Perspective(double fieldOfView);   // (0, π) の外か有限でなければ ArgumentOutOfRangeException
      public static Projection3D Orthographic { get; }
      public double FieldOfView { get; }                    // 正射影では 0
      public bool IsOrthographic { get; }
  }
  ```

- **箱の外の切り取り**（Issue #509 の決定 34）: 行 K1 では、カメラを当てる前に CPU で切る。点は、中心が箱の中（面の上を含む）なら描き、外なら描かない。縁にかかった印は丸ごと描く。線は箱の面で切り、箱の中にある部分だけを、行の順の 1 本以上の部分に分ける。部分の間には NaN の頂点を 1 つ置き、`DrawPolyline3D` がそこで線を切る。切った所の頂点は、切った面の座標をその面の値そのものにする。面の上の行はその行の頂点で部分が終わり、切り口の頂点を重ねない。箱の外の 2 行を結ぶ線分が箱の角か辺に 1 点で触れるだけなら描かない。有限でない行は、点では描かず、線では切る。頂点の数は 1 行につき 3 以下である（切れ目 1 つと切り口 2 つ）
  - 切り取った行はヒットテストに答えない。切り取りは、頂点ごとに元の行の番号（切り口と切れ目は −1）を一緒に出し、ヒットテスト（§13.8）は番号のある頂点だけを調べる
  - 切り取りは、正規化した箱の座標でなく、スケールの空間の差（§3.6）のままで行う。2 つの座標の間の写しは軸ごとの拡大と移動なので、箱の中かどうかも、面と交わる所も変わらない。箱の中の行は写し直さないので、丸めが増えない。遠い行への線分は、近い方の端から測って切る（箱の中の行から 1e300 離れた行へ結ぶ線分でも、切り口の位置が崩れない）。両端とも箱の幅のおよそ 1e15 倍より遠い線分は、2 つの切り口が `double` で区別できないので描かない
  - 時間は 131,072 行の中央値で、全部が箱の中なら点 0.52〜0.54 ms・線 0.51〜0.64 ms、箱が範囲の中央の半分にあるランダムウォークで点 0.18〜0.31 ms・線 0.83〜0.84 ms、半分が箱の中にある乱数（ほとんどの線分が面をまたぎ、頂点は 235,745）で点 0.91〜0.93 ms・線 8.2〜8.6 ms だった。割り当ては 0 B（NativeAOT の Release、i5-13400F、400 回を 3 度。ほかの仕事と共有した機械。Issue #839）。同じ 3 つの場面の `BoxClipBenchmarks`（JIT）の平均は、点 0.25・0.09・0.56 ms、線 0.31・0.38・3.41 ms だった。2 行ずつの 128 ビットで比べる。NativeAOT の既定の発行では 256 ビットの命令が使われないためである
- **軸の箱**（決定 5）: 箱の面・グリッド・軸の線・目盛りは、CPU が倍精度で投影し、既存の 2D のコマンド（`DrawPolyline`・`DrawRect` の塗り）で描く。深度を使わない
  - 面と辺の選び方は matplotlib と同じである（v3.10.0 の `lib/mpl_toolkits/mplot3d/axis3d.py`）。軸ごとに、向かい合う 2 つの面のうち、投影した深度の平均が遠い方を描く面にする（`_get_coord_info` 269〜299 行、`active_pane` 404〜415 行）。真横から見て 2 つの軸の深度の平均が等しいときの規則も同じにする（288〜297 行。上の軸は z に固定なので、`_vertical_axis` が 2 の場合だけを持つ）。箱の中心を見るカメラでは、向かい合う 2 つの面のうち、カメラの向き t の成分が負の軸は上の端の面、正の軸は下の端の面が必ず遠いので（どの射影と縦横比でも）、実装は投影をせずに t の符号で選ぶ。t の成分の大きさが 1e-9 以下なら、その軸の 2 つの面を同じ遠さとして扱う（何周か回して真横に戻ったときの丸めは 1e-15 ほどで、matplotlib の許容差 2.2e-16 では同点の規則を外れ、目盛りの辺が反対側へ飛ぶ。Issue #839）。3 つの遠い面が会う角を `minmax`、その反対のカメラに近い角を `maxmin` とする（587〜588 行）。グリッドの線は、目盛りの位置で、ほかの 2 つの軸の遠い面の上を `minmax` の交線を通って引く（633〜667 行）。軸の線を置く辺は `_get_axis_line_edge_points`（311〜333 行）、目盛りの向きは `_get_tickdir`（360〜402 行）と同じ選び方にする
  - 描く順（決定 5 の読み方。Issue #509 の決定 21、PR #520 で確かめた点）: 面とグリッドは、データの層より前に描く。カメラは箱の外にあり、遠い面は箱の中のどの点よりも奥なので、深度なしで先に描いても、データを隠さない（推論）。軸の線と目盛りは、データの後に描き、データの上に乗る。軸の線を置く辺は、少なくとも 1 つの座標が `maxmin` の値で、カメラに向いた面の上にあるので、正射影では、箱の中のどの点もそれより手前にない（推論）。透視では、カメラが `maxmin` の側の面より内側にあるとき（既定の視野角 π/4 の立方体では、その軸の t の成分が 0.22 より小さいとき）、箱の中の点が軸の線より手前に来ることがある（Issue #839）。そのときも、軸の線と目盛りはデータの上に描く。ラベルと軸のタイトルは、上の項のとおりオーバーレイに描く。matplotlib は面・グリッド・軸の線を先に、データを後に描き、深度を使わない（`axes3d.py` 458〜470 行）。手前の辺の軸の線がデータの上に乗る点は、matplotlib と違う。全部をデータの前に描く形（matplotlib と同じ）は、手前の辺の線がデータに隠れうるので採らなかった（決定 21）
  - 行 K1c の配置（Issue #857）: 箱を置く矩形は、パネルの矩形から、目盛り・ラベル・タイトルの余白を四方に引いたものである。余白は、左右が T + G + ラベルの大きさの 3 倍、上下が T + G + ラベル 1 行の高さで、どれかの軸にタイトルがあれば G とタイトル 1 行の高さを足す（T と G は §4.6）。カメラにもラベルの文字にもよらないので、回しても箱の大きさは変わらない。長いラベルは、箱と外接球のすき間へ伸びる。3 倍の根拠は見た目だけである。横長の図とファセットで箱が小さく見えることは、回しても大きさが変わらないことを優先して受け入れた（決定 44）
  - 面の塗りは、箱の 8 つの角を投影した点の凸包を、`Theme.PanelBackground` で 1 度に塗る。遠い 3 面を投影すると凸包をちょうど覆うからである。凸包は、角の前後の整数の画素で縦に切った台形（`DrawColumns`）にする。隣どうしの台形が 1 つの画素を分け合わないので、縁の合成で継ぎ目が見えない
  - グリッドは、遠い面の辺と、目盛りの位置の線を、1 本の切れ目のある折れ線にして `Theme.GridColor` で描く。交わる所を 2 度塗らない。`ShowGrid` が偽なら、辺も描かない
  - 線の記録とワーカー（Issue #843 の決定 1、行 K1c で測って入れた）: 8,192 行以上の実線（破線でなく、結合と端が丸）は、隣り合う行の組 4,096 個ずつに分け、列の読み・箱での切り取り・投影を 1 つの仕事としてワーカーと描くスレッドで進める（`LineJobs3D`、§8.1）。決定は層ごとに分ける形だが、箱の面をまたぐ線は 1 層だけで 16.7 ms を超えたので、層の中の行で分けた。層が何枚でも同じように効く。行の組 1 つが残す線分は多くても 1 本で、実線の線分は互いに依らないので、仕事 k は `RenderList` の線分の配列の、自分の行の位置から直に書く。終わった後に間を前へ詰めると、1 つのスレッドで書いた記録とバイトまで同じになる。破線と丸でない線は、前の線分までの長さと向きを使うので、描くスレッドだけで記録する。破線と、8,192 行より短い系列に分けた線は、行 K1d でワーカーに分ける（131,072 行 × 4 層の破線の記録を含む CPU の p50 は 19〜20 ms）。4,096 は、2,048 と差がなく、8,192 と 16,384 より速かった。8,192 は、9 系列に分けた線（1 系列約 14,500 行）が 16,384 では分けられず、CPU の p50 が 15〜16 ms だったのを 8〜9 ms にした値である（`docs/benchmarks/k1-3d.md`、Issue #509 の決定 52）
  - 仕事の作業域（倍精度の列 4 本と、切り取った頂点、約 330 KB）は、スレッドごとに最初の仕事で 1 度作って残す。スケールの `Forward` はワーカーからも呼び、その例外は、終わりを待った後に描くスレッドで投げ直す
  - 目盛り（決定 37）は、箱を真横から正射影で見たときの辺の長さ ⌊h / √3 · min(幅, 高さ)⌋ 画素で選ぶ（h は箱の半分の大きさ）。間隔はどの軸も `TickSpacingY` を使う。どの軸も画面で縦に立ちうるからである（決定 53）
  - ラベルは、目盛りの向きに、目盛りの端から G だけ離して、横書きで置く。隣のラベルと、縦に重なり、横のすき間がラベルの大きさの半分より小さいときは、重ならなくなる最小の間隔 n を探し、n 個ごとに 1 つだけ出す（決定 54。目盛りの線は間引かない）。2 つの軸の辺が会う角で、x・y・z の順に前の軸のラベルと重なるラベルは出さない。画面で 1 行の高さより短い軸は、軸の線だけを描く（決定 54）
  - 軸のタイトルは、辺の中点から、画面で辺に垂直な外の向きに、ラベルの先へ横書きで置く。プロットの矩形からはみ出すときは、中へ寄せる。ファセットでは、どのパネルにもタイトルを出す（決定 45）
  - 2D のコマンドで描くので、線の画素への合わせ方（§4.6 の偶数と奇数の太さの規則）と不変条件 11 がそのまま当たり、画素は厳密に比べられる。Makie は面とグリッドを深度つきで 3D のシーンに描く（`axis3d.jl` 655〜685 行）が、それでは 2D の線の画素への合わせ方を当てられない

### 13.3 散布（点群）: 八分木の LOD

- §3.4 の並べ直しを 3 次元で行い、八分木の節点を写しの連続した範囲にする
- **加法方式**（Issue #470 の決定 6）: 元の点は、どれか 1 つの節点にだけ入る。節点の代表の点は、写しの並べ替えで持ち、別の列に写さない。追加のメモリは節点の表だけである。描くときは、選んだ節点の点に、その祖先の節点の点も重ねる
- **間引き**（決定 7）: 決まったシードでシャッフルした入力について、64³ の格子のセルごとに最初の 1 点を節点に残す。シードが決まっているので、同じ入力から同じ八分木ができる（不変条件 11）。格子は、Issue #470 の決定 7 の 128³ を、試作（Issue #477）の結果で 64³ に直した（Issue #477 の決定 7）。子のある節点の点は、格子のセルの数の 64³ = 262,144 点までである。試作の 1e8 点・予算 1e7 では、64³ が予算の 99.4 %（9,938,617〜9,946,121 点）を描いた。128³ は根が最大 2,097,152 点を持つので予算の刻みが粗く、8,369,994〜8,929,317 点しか描けなかった。32³ は 1e8 点で 27,106〜37,449 節点になり、予算 2e7 ではフレームの CPU の時間の p95 が 1.19〜1.65 ms だった（64³ は 0.26〜0.66 ms）
- 描画は、画面上で大きく見える節点から順に点を描き、次の節点で点の予算を超えるところで止める。予算は点の数で数え、既定は 1e7 点である（Issue #477 の決定 8）。印の面積は掛けない。試作の 1e8 点・予算 1e7 で、直径 6 px の円（面積は 2 px の 9 倍）の GPU の時間の p95 は、同じ組の 2 px の円の 1.01〜1.19 倍（範囲の上端どうしの比。塊の格子 64³ で 9.92 / 8.35 = 1.19）にしかならなかったためである。予算 1e7 の GPU の時間の p95 は最大 8.44 ms（6 px で 9.92 ms）で、要件 P-11 の 16 ms のうち、試作にない整数の位置の戻しと軸の箱に半分ほどを残す。予算 2e7 では、塊の分布が 17.10〜17.99 ms で 16 ms を超えた
- **節点の中の点の順**（Issue #477 の決定 4）: GPU に置く点は、節点の中を優先度の順（間引きのシャッフルした入力の順）に並べる。試作の 1e8 点の塊の分布で、Morton の順より GPU の時間の p50 が 0.24〜0.66 ms 短かった（一様な分布では差が 3 回の範囲の中）。CPU の写しは節点の中も Morton の鍵の順のままにする。ヒットテストが鍵の二分探索で節点を分けるためである
- **写しと節点の表のメモリ**（要件 P-8 の例外、Issue #477 の決定 20）: 写しは 1 点 16 B（試作は、節点の角からの `int32` の x・y・z の 12 B と元の行の `uint32` の 4 B）で、元の `float32` の x・y・z（12 B）の 16 / 12 = 133.3 % である。節点の表は 1 節点 32 B で、試作の格子 64³ では元の 0.0125〜0.0337 %（1e7 点と 1e8 点、一様と塊）、写しとの合計は 133.35〜133.37 % だった。1e9 点では写しが 16 GB になる。試作のプロセスは、構築のために鍵 8 B、順 4 B、作業用 13 B を 1 点ごとに足して持ち、1e8 点でピークの作業セットが 5.32 GB（1 点 53 B）だった。これは試作の配列の持ち方で、製品の構築のメモリは行 K2 で測る（§9）
- **八分木の定義**（行 K2、Issue #848）: 構築の分け方によらず、データとシードと定数だけで決まる。段 ℓ の立方体に届いた点が 10,000 点以下なら、その節点がすべて持ち、子はない。それより多ければ、段 min(ℓ + 6, 21) の格子のセルごとに優先度の最も小さい 1 点を持ち、残りを段 ℓ + 1 の立方体へ送る。優先度は、行番号（層の最初の行から数える）とシードから SplitMix64 の仕上げの関数で作る。この関数は全単射なので、同じ優先度の点はない。立方体の軸ごとの範囲は、有限な値の最小から最大までである。3 つの値のどれかが有限でない行は入れない
  - **最も深い段**（Issue #477 の決定 29）: 段 21 の 1 つの立方体に 10,000 点より多く届いたら、鍵ではもう分けられない。行の順に 262,144 点ずつの節点に切り、2 つ目からは 1 つ目の子にする。同じ位置の点が 1e9 個あっても、表の深さは増えない
- **節点の表**: 32 B の行に、立方体の番号（鍵の上位 3ℓ ビット）、写しの最初の位置、点の数、部分木の終わりの行番号、部分木の最小の元の行、段、位置の粗さを持つ。行は行きがけ順で、最初の子は次の行、次の兄弟は部分木の終わりの行である。部分木の最小の行は、ヒットテストが行の小さい方を探すのに使う
- **写しの位置**: 位置は、節点の立方体の一辺を 2^31 とする整数で、点の位置を切り捨てる。値の範囲に占める割合を 53 ビットに切り捨て、その上位 21 ビットを格子のセルにするので、位置は必ず自分の立方体の中に入る。書き込みの段では、下の桶の立方体から下の 32 ビットを置く。桶より 2 段以上深い節点では、下のビットが 0 になる（表の「粗さ」）。したがって位置の誤差は、節点の一辺の 2^-31 と桶の一辺の 2^-32 の大きい方より小さい。最も大きいのは根の節点の点で、範囲の 2^-31 である。範囲の 1e-6 倍まで拡大した 1,000 画素のパネルでは、最大で約 0.47 画素になる
  - 写しは、桶より上の節点の点を先頭に置き、その後に桶ごとの節点を行きがけ順に置く。どの節点の点も続いている。同じ立方体に桶より多くの点が集まるとき（下の「桶」）だけ、1 点ずつの節点を桶の終わりに置く
  - 行番号は 4 B で持ち、最大の値 2^32 − 1 を「行がない」印に使うので、八分木の行は 2^32 − 1 行までである。それを超える入力は例外にする
- **伸びる表**（行 K2 の後半で組み込む）: 索引に渡す列は、ほかの索引と同じく、行数を固定した列（§3.5 の「ピン」）にする。構築は、始めるときと範囲を決めるときに列の長さを読むので、伸びる列をそのまま渡すと、列ごとに違う長さを読むことがある。行が増えたら、新しいピンで作り直す（§4.8 の「伸びる表」）
- **構築の段**: §3.4 の索引と同じ状態と公開と取り消しで、ワーカーが次の順に作る。2D の索引の数える段・表・写しの置き場所（ネイティブメモリか一時ファイル）をそのまま使う
  1. 軸ごとの範囲を求める
  2. 鍵を数え、1,048,576 点以下の立方体（**桶**）に分ける。段 5 で数え、桶より多い立方体だけをさらに数える
  3. 点を桶へ書く
  4. 桶をまたぐ間引き（下の項）
  5. 桶ごとに、鍵で安定に並べ、節点に分け、同じ場所へ書き戻す。桶より上の節点に入る点は別に取り分ける
  6. 節点を 1 つの表につなぎ、取り分けた点を写しの先頭に置く。そのために桶の点を後ろへずらす
  7. 節点の中のセル（下の項）を作り、公開する
  - 桶の大きさは結果を変えない。桶の点の数は、葉の 10,000 点に、祖先が 1 つの立方体から取りうる点の数（64³ / 7 と、段ごとに 1 点）を足した数より大きくする。これより小さいと、桶に分けた立方体に、祖先が取った後で 10,000 点以下しか残らず、定義では葉になる立方体を分けてしまう
  - 桶の点がすべて 1 つの鍵を持ち、しかも桶より多いときは、並べずに順に読み書きする。作業用のメモリは点の数で増えない
- **桶をまたぐ間引き**: 段 ℓ の節点の格子のセルは、ℓ + 6 が桶の段以上なら桶の中にあり、桶ごとに間引ける。それより浅い節点のセルは、いくつかの桶を含む。各桶はその節点に、多くても 1 段に 1 点しか渡さない。そこで桶ごとに優先度の小さい順に（桶の段 − 6）点を拾い、1 つのジョブが上の段から順に、同じセルの桶の先頭どうしを比べて、最も小さい点を節点に渡す
- **節点の中のセル**: 節点の立方体を、8 等分する回数ごとのセルに分け、セルごとに最初の点（節点の中の番号）と最小の元の行を 8 B で持つ。ヒットテストだけが使う。最も深いセルは、節点の点の数を割って平均 128 点以下になる深さで止める（鍵の格子より深くはしない）。セルの数は節点の点の数を超えない。1e8 点の一様と塊では、節点の表と合わせて元の列の約 2 % だった。セルがないと、節点を分けるたびに写しを二分探索し、行を 1 つずつ読むことになる。1e8 点の塊の分布で、セルはヒットテストの p99 を 4.5〜4.6 ms から 1.5 ms に縮めた（ほかの条件は同じ。`docs/benchmarks/k2-octree.md`）
- **節点の選び方**: 節点の画面上の大きさは、立方体の 3 つの辺を画面へ写した長さ（画素）の 2 乗の和の平方根で、立方体のうち軸の箱の中にある部分の中心で測る（投影のヤコビアン）。中心が箱の中にあるので、カメラの後ろに出ない。大きい順に選び、同じ大きさなら表の行の小さい方を先にする。子は親を選んだ後に候補になる。次の節点の点を足すと予算を超えるところで止める。止まったところから予算を上げて続けられ、大きい予算の一覧は小さい予算の一覧で始まる
  - 軸の箱（見せている範囲）と交わらない立方体と、パネルの 4 つの辺のどれかの外側にすべて出る立方体は、部分木ごと除く。パネルの外側には余白（印の半径）を指定できる
  - 根の点より小さい予算では、1 つも選ばない（Issue #477 の決定 29）
- **レイのヒットテストの探し方**: 次の 2 段で答える
  1. 最も近い距離 d を求める。立方体を、箱で切った部分の画面の距離の下限の順に取り出し、下限が d 以上になったら止める。節点の中は、セルで 8 つに分けて同じ下限で絞る。セルより下は、写しが鍵の順なので二分探索で分ける。64 点以下になったら 1 点ずつ測る。d + 0.5 画素（その時点の d）以内で半径の中にもある点は、答えになりうる点として覚えておく。d が縮んで外れた点と、より近くて行も小さい点がある点は捨てる。行の順がばらばらなら数点で済むが、行が進むほどカーソルに近づくデータでは 1 点も捨てられない。そこで覚えるのは 64 点までとし、超えたら覚えるのをやめる。1 点の仕事は 64 点との比較までなので、時間は点の数の 2 乗にならない
  2. d + 0.5 画素（と半径の小さい方）の中で最も小さい行を求める。答えの初めの値は、覚えておいた点の最も小さい行である。下限が d より小さい立方体の点は 1 ですべて測ってあるので、読み直さない。そのために、立方体の下限は外側の立方体の下限より小さくしない。ただし、1 で覚えるのをやめたときは、覚えていない点が答えになりうるので、これらの立方体も読み直す。どちらの場合も、1 つの点を測るのは段ごとに 1 回までである。節点を、部分木の最小の行の順に取り出し、その行がすでにある答え以上になったら止める。立方体がすべて円と箱とパネルの中にあれば、部分木の最小の行がそのまま答えになる。節点の中も、セルの最小の行で同じように絞る
  - 点は 4 点ずつ、`float` の 128 ビットのベクトルでふるいにかけ、残った点だけを `double` で測る。ふるいは、丸めの誤差の上限だけ広く残す。`float` で表せない大きさの値では、すべて残す。したがって、答えは全部の点を `double` で測ったときと同じになる
  - 半径の端、箱の面、パネルの辺の上の点は答える。位置は切り捨ててあるので、箱の下の面では、切り捨てた幅だけ外の位置も面の上とみなす
  - 段 21 の 1 つの立方体に 65 点以上あり、その立方体の画面上の大きさが 0.001 画素以下なら、そのすべてを 1 か所にあるとみなす（Issue #477 の決定 29）。同じ位置の点を何億個も 1 点ずつ測らないためである。代表には、箱とパネルの中に見えて、その時点の d + 0.5 画素（と半径の小さい方）の中にある最初の点を使う。箱の面やパネルの辺がこの立方体を通ると、立方体の先頭の点は見えないことがあるからである。鍵が同じ点は行の順に並ぶので、最初に見える点が、見える点のうち最も小さい行を持つ。見える点がないときだけ、その立方体の点をすべて調べる。距離 d は、この扱いをしたときだけ、最大で 0.001 画素ずれる
  - 答えは行と d である。答えた点の画素は、呼び出し側が列の値から求める。写しの位置より正確である
- **GPU に置くページ**（Issue #477 の決定 21）: 写しを GPU に置くときは、続いた節点をまとめたページ（構造化バッファ）に分け、どのページも 2^23 = 8,388,608 点（16 B で 2^27 B = 128 MiB）以下にする。節点のビューは自分のページの中に作る。試作は全点を 1 つの構造化バッファに置き、節点ごとにその一部を指すビュー（`FirstElement` は節点の最初の点）を作っていた。1e7 点（160 MB）ではすべて作れたが、1e8 点（1.6 GB）ではバッファ全体のビューは作れたものの、節点のビューのどれかを D3D11 が `E_INVALIDARG` で断り、18 回とも 1 フレームも描けなかった。どの上限に当たったかは分かっていない（デバッグ層を有効にしていなかった）。1e7 点ずつのページに分けた版では、1e8 点の 18 回がすべて描けた。8,388,608 点は、試作で作れた 1e7 点のページより小さく、D3D11 がどの資源にも保証する大きさ 128 MB（`D3D11_REQ_RESOURCE_SIZE_IN_MEGABYTES_EXPRESSION_A_TERM`）にも入る。子のある節点は 262,144 点まで、子のない節点は試作で 10,000 点までなので、1 つの節点の点は 1 つのページに収まる。ビューを作れなかったときは、節点の番号と点の範囲を書いた例外にする。1e9 点の写し（16 GB）は参照機の GPU のメモリ（8 GB）に入らないので、どのページを GPU に常駐させるかは行 K2 で決める
- **構築の時間**（Issue #477 の決定 10）: 目標は、行 K2 の 2 本目で決めて要件に書く。試作の 1e8 点の構築は、ワーカー 8 本で 3.6〜5.5 秒（格子 64³ で 3.8〜4.3 秒）だった。ほかのプロセスが CPU を中央値 2.4〜2.9 コア、最大 14 コア使っていた時間帯の値で、その影響は分けていない。行 K2 の製品の構築は、ワーカー 8 本で、1e8 点が 2.7〜4.6 秒、1e9 点（列は写像したファイル、写しは一時ファイル）が一様で 76 秒、塊で 46 秒だった（1e9 点は各 1 回。`docs/benchmarks/k2-octree.md`）
- **K-7 のレイのヒットテスト**（Issue #477 の決定 9・26）: 全部の点から、半径の中で画面の距離（カーソルを通るレイからの、画面に投影した距離）が最も近い点を答える。最も近い距離 d から d + 0.5 画素の中では元の行の小さい方を答え、深度で隠れた点にも答える。行 K1 の小さい道（§13.8 の「行 K1 のヒットテスト」）と 2D（Issue #471 の決定 16・21）と同じ基準で、層の行の数で道が替わっても答えは変わらない。立方体を取り出す順と打ち切りの条件は、上の「レイのヒットテストの探し方」に書いた。描いていない節点の点にも当たり、答えは全点を調べた答えと同じになる。目標は要件 P-16（1e9 点で p99 3 ms 以下、1e8 点で 1 ms 以下、半径 4 px。負荷の条件も要件に書いた）である。試作（Issue #477）は、この基準でなく、半径の中でカメラからの深さが最も小さい点（最も手前の点）を、立方体を囲む球のカメラからの距離の順に取り出して答える形を測った（総当たりも同じ基準）。その格子 64³ の 1e8 点で p99 0.090〜0.393 ms（最大 0.687 ms）、投影した点の p99 は 1,097 点以下だった。画面の距離の基準では深さで打ち切れないので、時間は行 K2 で測り直す（Issue #477 の決定 26）。カーソルに届きうる立方体の点を全部投影する形は、1e8 点の塊で p99 44.28〜62.22 ms、描いた節点だけを探す形は予算で選ばれなかった節点の点に当たらない。行 K2 の計測では、1e8 点の p99 が 0.78〜0.97 ms（ほかのプロセスの負荷が約 1 コアのとき）、1e9 点の p99 が 1.59〜2.60 ms だった。初めの目標の 1 ms を超えたので、1e9 点の目標を 3 ms に改めた（Issue #477 の決定 28）。手前で打ち切る試作と違い、カーソルのレイが貫く立方体の点は、すべて距離を比べる必要があるためである（`docs/benchmarks/k2-octree.md`）
- **止まったときの描き足し**（決定 8）: 視点が止まったら予算を上げ、画面で大きい節点から順に、次の節点を、残した色と深度へフレームをまたいで足す（要件 K-2）。描く節点の集合は視点と予算だけで決まり、そこまでに通った視点に依らない（不変条件 11）。視点の変更には範囲の変更（ズームとパン、§13.8）も含み、回転と同じく、残した色と深度を捨てて描き直す（PR #476 のレビュー）。半透明の方式は WBOIT で、合成が加算なので、フレームをまたいで足しても、同じ順で一度に描くのと同じ結果になる（§13.7、Issue #483 の決定 1）。ただし、半透明を累積した後に不透明の点を足すフレームは、WBOIT の 2 枚を捨てて半透明の層を描き直す（§13.7、Issue #483 の決定 4、PR #494 のレビューで決めた細部）
- **描き方**（決定 9、Issue #477 の決定 1）: 印のパイプライン（`DrawMarkers`、§5.1）に深度を足す形で描く。点ごとに四角形を 1 つ作り（`DrawInstanced(4, N)`、選んだ節点ごとに 1 回）、深度は `D32_FLOAT` に LESS で検査して書く（試作は色を混ぜずに測った。縁の扱いは下の項）。試作（Issue #477）の 1e7 点・1,920 × 1,080 の参照機で、GPU の時間の p95 は直径 2 px の円で 7.17〜7.23 ms、1 px の正方形で 6.82〜6.88 ms だった。計算シェーダのラスタ化（32 ビットの深度の `InterlockedMin`、深度が最小の点の番号の `InterlockedMin`、番号から色を引く全画面のパスの 3 パス）は、1e7 点では p95 5.22〜6.04 ms と短かったが、GPU が P0 にいた時間が 6〜12 %（クロックの中央値 315〜435 MHz）の値で、1e6 点の一様な分布では p95 6.44〜7.92 ms と印のパイプラインの円（5.60〜5.85 ms）より長かった。印の形・大きさ・半透明を 1 つの経路で描けるのは、印のパイプラインのほうである
  - 試作は、深度を書くために縁の硬い円（混ぜない）で測った。√2 画素より小さい硬い円は画素を覆わないことがあり、1 DIP の円では点が落ちうる。行 K1 の印は、縁を被覆で混ぜて深度を書く `half`（2 回描く。ADR 0004）で描く。八分木の点の印の形と DIP の大きさの扱いと、`half` で描いたときの時間は、行 K2 で測って決める（Issue #477 の決定 12・27）
  - **WARP**（Issue #477 の決定 11）: WARP では時間を測らない。WARP は決定性と画像の試験に使い、時間は参照機のハードウェアで測る。試作では、WARP で 3 つの描き方のどれも、同じフレームを 2 度描いて同じバイトになり、別のプロセスの 2 回で画像の SHA-256 も一致した。参照機でも 2 度の描画は一致した。WARP と参照機の画像は、一致するとは限らない（1e6 点の一様な分布で描いた画素の数が 2 違った）

### 13.4 線（軌跡）

時系列の M4（§5.5.1）は、画素列の順が点の順と一致することに頼る。3D の投影ではこれが成り立たないので使えない。3D の線は、画面上の誤差に上限（既定 1 画素）を決めた間引きで描く（要件 K-3）。行 K0b で次のように決めた（設計は Issue #481、値は試作の Issue #488）。

- **誤差は軸ごとの成分**（決定 1）: 単純化の誤差を (ex, ey, ez) の 3 成分で持ち、それぞれを軸のスケールの空間で測る。画面上の誤差は ‖(kx·ex, ky·ey, kz·ez)‖ に投影の倍率を掛けた値で抑える。k は、軸の範囲から軸の箱への倍率である。ズームとパンは軸ごとに範囲を変える（§13.8、Issue #470 の決定 10）ので、1 つの 3D の距離で測った誤差では、軸ごとに拡大の度合いが違う画面で上限を保てない
  - **成分の測り方**（Issue #488 の `## Result` の「足した問い」）: 頂点 $i$ ごとに、視点に依らない弦の上の点 $q_i$ を決める。$q_i$ は、各軸をデータの範囲で [0, 1] に正規化した空間で、頂点 $i$ に最も近い弦の点である。節点の誤差 $e = (e_x, e_y, e_z)$ は、その節点が受け持つ区間の中の全部の頂点の $\lvert p_i - q_i \rvert$ の軸ごとの最大に、部分木の最大を伝えたものである。軸ごとの倍率 $k$ をかけても弦は弦に写るので、どの $k$ でも $\mathrm{dist}(k \odot p_i, \text{弦}) \le \lVert k \odot e \rVert$ が成り立つ。回転は長さを保つので、画面上の誤差は投影のヤコビアンの上限 × $\lVert k \odot e \rVert$ で抑えられる。分割した頂点の距離だけでは、区間の中のほかの頂点の距離の上限にならない。誤差は区間の包む箱の幅で割り、半精度に切り上げて持つ。切り上げなので上限は崩れない。1e6 頂点の検算（ランダムウォークとノイズのあるらせん × 区間 3 つ × 分割点の距離 2 つの 12 組、オービットと 3 つの拡大の場面の 60 フレーム）で、上限を超えた頂点も、区間の包む箱で覆われない頂点も 0 だった
  - 上限に余裕があるぶん、取り出す頂点は、その視点だけで画面の DP を行った数より多い。1e6 頂点の検算で、オービットは p95 で 1.05〜2.25 倍、拡大の場面は p95 で 4.9〜15.5 倍だった
  - **分割点を選ぶ距離**（同）: 正規化した空間の垂線の距離にする。上限の正しさは分割の選び方に依らず、変わるのは頂点の減り方だけである。L∞ の距離と比べると、頂点の数の差は ±1.1 % で、構築は垂線のほうが 16〜17 % 速かった（区間 2^16）
- **頂点ごとの加法の重要度**（決定 2）: Douglas–Peucker（DP）の分割を二分木に保存し、頂点ごとに、その頂点が分割で入ったときの誤差を持つ（BLG 木、van Oosterom と van den Bos 1990。読んだのは van Oosterom の Reactive-tree の論文、Auto-Carto 10 §4 pp.400–401、https://cartogis.org/docs/proceedings/archive/auto-carto-10/pdf/the-reactive-tree-a-storage-structure-for-a-seamless.pdf 、と講義ノート https://cs.nyu.edu/~yap/classes/visual/98sp/lect/l13/l_7.html 。1990 年の原典は入手できていない）。描くときは、画面上の誤差が許容以上の頂点を順に取り出す。段ごとに単純化した列の写しは持たない。DP の誤差は木を下っても単調に減らない（同論文 Figure 6: "It is not a monotonically decreasing series of values."）ので、各節点に部分木の誤差の最大を伝え、その最大が許容を下回る部分木には降りない。これで上限を保つ。八分木の加法方式（§13.3、Issue #470 の決定 6）と同じ形である
- **区間は頂点の数で固定**（決定 3）: 頂点の列を、2 の冪の決まった数の頂点の区間に分け、区間の大きさはチャンク（§3.2、2^20 要素）の大きさの約数か倍数にし、区間の境界がチャンクの境界に重なるようにする。区間は 2^14 頂点で、1 つのチャンクに 64 個入る（Issue #488 の決定 1）。区間ごとに、包む箱と誤差の最大を付ける。NaN による線の切れ目は、区間を切らずに区間の中の印で持つ
  - 試作は 2^14・2^16・2^18 を 1e8 頂点で比べた（1 巡、各大きさ 2 回）。2^14 が、ランダムウォークのオービットの時間（p50 で 2^16 より 1.5〜2.3 %、2^18 より 2.4〜3.7 % 短い）、構築の時間（ランダムウォークで 3.23 秒。2^16 は 3.57〜3.58 秒、2^18 は 3.85〜3.89 秒）、木の平均の深さ（ランダムウォークで 15.1、らせんで 23.0。2^18 は 19.7 と 27.5）のどれでも最も小さかった。差は 4 % 以内である。2^18 は区間の中の位置が 2 B に収まらない（下の「節点は 1 頂点 8 B」）
- **節点は 1 頂点 8 B**（Issue #488 の決定 3）: 節点ごとに、誤差 $(e_x, e_y, e_z)$ を 3 つの半精度（6 B）で、分割点の区間の中の位置を 2 B で持ち、1 つの配列に詰める。1 頂点 8 B で、元の float32 の x・y・z（12 B）の 8 / 12 = 66.7 %、float64（24 B）の 33.3 % である。区間の包む箱は 1 区間 24 B で、1e8 頂点では ⌈1e8 / 2^14⌉ = 6,104 区間 × 24 B = 146,496 B、元の float32（1.2 GB）の 0.012 % である。節点は要件 P-8 の例外にし、箱は 10 % に入れる（オーナーの決定）。試作では、詰めた配列は、誤差と位置を分けた配列（位置を `uint` の 4 B で持つ 1 頂点 10 B、83.3 %）と同じ頂点を同じ順で出し、1e8 頂点のランダムウォークの 1 スレッドの取り出しで p50 が 12.5 % 短かった（94.9〜95.3 ms と 108.0〜108.4 ms）
- **回転はフレームの外で 1 画素まで取り出す**（Issue #488 の決定 2・4・6。Issue #481 の決定 4 の頂点の予算を置き換えた）: フレームのスレッドは毎フレーム視点を出し、その時点で最新の取り出しの結果を描く。取り出しは 8 本のスレッドで行い、16 区間のブロックを共有のカウンタから取って、各区間を深さ優先で 1 画素の上限までたどる。取り出すのは、出ている最新の視点である。その視点をすでに取り出したなら、次の視点を待つ。画面上の誤差はいつも 1 画素で、頂点の予算は置かない。1 画素のまま 16.7 ms のフレームに収まる形はなかった: 同じ 8 本の取り出しをフレームの中で待つと、1e8 頂点のランダムウォークのオービットで p50 17.8〜19.2 ms、p95 20.1〜21.8 ms だった
  - 費用（1e8 頂点、ランダムウォークのオービット、3 巡）: 線は視点に 2〜3 フレーム遅れて追う。線の古さ（表示したフレームの番号から線の視点のフレームの番号を引いたもの）は p50 2・p95 3・最大 3 フレーム、視点を出してから結果が出るまでの遅れは p50 26.7〜29.3 ms・p95 33.7〜37.4 ms、結果は 1 秒に 46.3〜56.6 回で、結果のないフレームはなかった。回している間は 8 本のスレッドを使い続ける。ノイズのあるらせんのオービットは、どの巡も線の古さが 1 フレームだった
  - 拡大の費用: x だけを 1,024 倍まで拡大する場面（zoom-x）では、1 フレームの頂点が最大で約 400 万（ランダムウォーク）〜450 万（らせん）になり、線の古さは p95 5〜7・最大 7〜8 フレーム（約 117〜133 ms）、遅れの p95 は 51.3〜65.3 ms になった。表示は 60 Hz、誤差は 1 画素、結果のないフレームは 0 のままだった。z だけと 3 軸ともの拡大では、ランダムウォークの線の古さは p95 1 フレームだった
  - フレームのスレッドの仕事は 1 フレーム 33.8 µs 以下だった。取り出しの確保は 0 B である（フレームの中で待つ形の計測。フレームの外の形の計測は確保を数えていない）。値を測ったときの機械の負荷は、要件 P-17 にある
  - 1 画素は、線を取り出した視点での誤差である。回している間は、古い視点の線を今のカメラで描き、その線を暫定として知らせる（不変条件 4、Issue #488 の決定 8）。今の視点では 1 画素を保証しないので、八分木の暫定（§13.3）と同じ扱いにする。今の視点の線が届いたら暫定でなくなる。古い視点の線を今の視点で描いたときの誤差は、行 K3 で測る（§9）
  - ヘッドレスの描画と入力の再生は、今の視点の取り出しを待ってから描く（不変条件 11、Issue #488 の決定 9）。待たないと、描く線が取り出しの速さで変わり、WARP で同じ画素が出ない。ボリュームの「ヘッドレスの描画は全部そろうまで待つ」（§13.6）と同じ形である
  - 取り出しは、既存の `PlotWorkerPool` のワーカー 8 本で、通常の優先度で行う（要件 N-12、Issue #488 の決定 10）。線のための専用のスレッドは持たない。試作は優先度 High で測ったので、通常の優先度での遅れは行 K3 で測る（§9）。回している間、取り出しは同じプールのほかの仕事と 8 本を取り合う。フレームの道の仕事（2D のパネルの M4 の抽出。フレームは `ExtractTogether` で待つ）、同じ図のほかのプロットのフレーム、索引とピラミッドの構築である。プールは今、フレームの仕事をピラミッドのチャンクや統計の先行計算より先に取り、呼び出し側のスレッドも仕事を取る（§8.1）。取り出しのブロック（16 区間）は、フレームの仕事より後に取り、ブロックの境で譲る（Issue #488 の決定 14）。フレームが待つのは、各ワーカーが取り出し中のブロック 1 つ分までである。試作のオービットの p50（17.8〜19.2 ms、382 ブロック、8 本）から平均すると約 0.4 ms、zoom-x の p95 からは約 1.4 ms で、最大は行 K3 の 2D のフレームの計測で確かめる（§9）。取り出しは 8 本を使い続け、線の遅れ 2〜3 フレームを保つ
  - 1 回の取り出しの頂点の数（オービットで約 36 万〜38 万、zoom-x で最大約 450 万）は画素の数で抑えられないので、不変条件 2 の例外にする（Issue #488 の決定 11）。上限の値は、行 K3 で取り出した線を GPU で描く時間を測って決める（§9）
- **段ごとに歩いて打ち切る道は持たない**（Issue #488 の決定 6）: 区間を段ごとにたどり、時間かたどった節点の数で打ち切る形は、どの巡でも 1 画素の取り出しが上の深さ優先の 8 本の 1.82〜1.83 倍遅く、打ち切ると達した誤差が p95 で 5〜6 画素になった。1 画素の取り出しの 74 % の節点をたどっても、p50 で 3.9 画素である。段ごとの順は木の深さの順で、誤差の大きい節点を先にたどらないためである。拡大のときの予備としても残さない
- 試作（Issue #488）の条件と、行 K3 で測るもの: §9 の「3D の線」
- まだ決めていないもの（行 K0b の残り）: 3D の半透明の線の結合で、重なる部分が二重に濃くなる扱い（2D の MAX の被覆との関係）

### 13.5 面とメッシュ

- 面（z = f(x, y)、等間隔と非等間隔の格子、1e8 セルまで。要件 K-4）: 行 K0c で次のように決めた（Issue #482）
  - **タイルの四分木**（決定 1）: 格子をタイルに分け、タイルの四分木にする。行 G9 のラスタと同じ形で、Ulrich 2002 の Chunked LOD の考え方である。タイルの段は画面上の誤差で選ぶ。Ulrich は、幾何誤差 δ の段の画面上の誤差を ρ = K·δ / D、K = W / (2·tan(FOV/2)) とする（D は視点からの距離、W はビューポートの幅の画素、FOV は水平の視野角。SIGGRAPH 2002 の発表スライド 17、http://tulrich.com/geekstuff/siggraph02-slides/ ）。カメラは軸の箱の外にあり、奥行きの幅が小さい（§13.8、Issue #470 の決定 16）。箱の外の切り取り（§13.8）はタイルの単位で捨てられ、非等間隔の格子もそのまま扱える。Geometry Clipmaps（Losasso と Hoppe 2004、https://hhoppe.com/geomclipmap.pdf ）は視点を中心にした入れ子の正則格子が前提で、外から箱を見るプロットと非等間隔の格子に合わない
  - **2 つ飛ばしの間引き**（決定 2）: 段の頂点は、元の格子の点そのものを 2 つに 1 つずつ残したものである。タイルと段ごとに、落とした点の z の最大のずれを z のスケールの空間で持ち、画面上の誤差の上限で段を選ぶ。x と y の誤差は 0 なので、軸ごとの拡大（§13.8）に耐える。z のスケールを変えたら段を作り直す。段の合計は、元の 1/4 + 1/16 + … ≈ 1/3 で、約 33 % のメモリが増える（Issue #482 の 2026-11-13 の採らなかった案の理由と細部のコメント）。試作（Issue #489）で測った段 1 から上の格子は、元の格子（10,240 × 10,240 セル、10,241² 点の `float` で 419,512,324 B）の 32.82〜33.31 % で、見込みのとおりだった。タイル 64² では 139,752,980 B（33.31 %）、共有する辺をタイルごとに写すと 144,072,500 B（34.34 %）である。これを要件 P-8 の例外にする（Issue #489 の 2026-11-14 の決定 3）
  - **高さのテクスチャ**（決定 3）: タイルの段を、z の `R32_FLOAT` のテクスチャとして常駐キャッシュ（§5.2）に置く。置く配列は、面が 260 × 260 の `R32_FLOAT` の配列で、ラスタと密度タイルの 258 × 258 の配列とは別である（下の「タイルは 64²、面は 260 × 260」、Issue #489 の 2026-11-14 の決定 5）。頂点シェーダが、格子の番号と x・y の座標の列から位置を作る。位置はタイルの基準からの差で、点の位置（§13.2、Issue #470 の決定 12 と、PR #476 のレビューで決めた細部の決定 17「GPU の基準はビューに従う」）と同じ考えである。非等間隔の格子では、x と y の座標の列も送る
  - **辺を縫う**（決定 4、Grill の第 2 巡）: 隣のタイルとの段の差を 1 以下に制限し、辺の形ごとの索引の列で隙間を縫う。余分な形がないので、半透明（§13.7）とワイヤーフレーム（要件 K-4）で縫い目が見えない。縫い方は視点だけで決まり、決定的である。段の差を制限するので、一部のタイルは画面上の誤差が求めるより細かい段で描く。Ulrich のスカート（スライド 30）とモーフ（スライド 27）は採らない（`docs/design-decisions.md`）
    - **割れ目の数え方**（Issue #489 の 2026-11-14 の決定 4）: 割れ目は、周りの 8 画素がどれも面である背景の画素（面の中に開いた 1 画素の穴）の数で数える。試作の初めの指標（左右か上下の 3 画素以内の両側に面がある背景の画素）は、スパイクの間の背景を数え、縫っても縫わなくても 846〜1,869 画素になったので使わない。この指標で、タイル 64²・面 260 × 260、3 つのデータ（滑らか・ノイズ・スパイク）× 2 つの格子（等間隔・非等間隔）のオービットの 12 フレーム（WARP）を、縫うものと縫わないもので数えた。縫った画像で数えた 26 画素は、どれも面の外の背景から 2.0〜2.2 画素の、面の輪郭の画素で、タイルの間の割れ目は 0 だった。縫わないと、面の中に割れ目が出た（spikes・非等間隔の 0 フレーム目に、面の外の背景から 88・129 画素内側の 2 画素）。縫った辺の頂点は隣の粗いタイルの頂点と同じ標本で、同じ計算で位置を作るので、同じビットの位置になる（試作の `Stitch.Vertex` と `SurfaceVS`）
    - この指標は面の輪郭の切れ込みも数え、幅 2 画素以上の割れ目は数えない。そこで行 K4 の試験は、縫った画像で数えた画素のうち、面の外の背景（いちばん大きい背景の連結成分）から 3 画素以上内側にあるものが 0 であることを確かめる。試作は 128²・256² のタイルとハードウェアの GPU では割れ目を数えていない
  - **タイルは 64²、面は 260 × 260**（Issue #489 の 2026-11-14 の決定 2）: タイル 64²（65 × 65 の頂点）を 260 × 260 の面に 4 × 4 = 16 枚置き、面を 100 % 使う。258 × 258 の面には 3 × 3 = 9 枚しか入らず、面の 57.1 % しか使わない（9 × 65² / 258² = 38,025 / 66,564）。段 1 から上を面に入れたメモリは、260 × 260 で元の格子の 34.35 %（144,123,200 B）、258 × 258 では 60.17 % になる。試作（Issue #489）では、画面上の誤差 1 画素・プール 256 MiB・1,920 × 1,080 のオービットで、予算に当たらずに 60 fps に入ったのは、滑らかな面（どのタイルの大きさも、GPU の p95 で 0.36〜4.38 ms）とスパイクの面のタイル 64²（14.95〜15.09 ms）だけだった。スパイクの 128²・256² は、毎フレームで予算に当たり、打ち切った後も約 1 億三角形で 22.0〜22.5 ms かかった。選択はタイルごとに段を決めるので、タイルが細かいほど、誤差の小さいところを粗い段のまま残せる（スパイクの面で、64² は 6,950 万三角形で誤差 1 画素を満たした）。面の形を変えても GPU の時間は同じだった（15.05〜15.10 ms と 15.03〜15.09 ms）。縫うために足したタイルは、スパイクの 64² の 1,923 枚（29 %）がいちばん多く、ほかは 0〜141 枚だった。CPU の選択の p95 は 64² で 1.92 ms 以下である
    - **面の配列は分ける**（Issue #489 の 2026-11-14 の決定 5）: 常駐キャッシュ（§5.2）は、`R32_FLOAT` について、面 258 × 258 の配列（行 G9 のラスタと行 R3b1 の密度タイル）と、面 260 × 260 の配列（面のタイル）の 2 つを持つ。予算（`DefaultBudget`、256 MB）と 1 フレームの送り（`FrameUpload`、4 MB）は 2 つで分け合う。どの種類も面を 100 % 使い、行 G9・R3b1 の面と試験は変わらない。プールを全部 260 × 260 にすると、ラスタと密度タイルは面の 98.5 %（258² / 260²）しか使わない
  - **タイルの予算と誤差を緩めること**（Issue #489 の 2026-11-14 の決定 1）: 1 フレームに描くタイルの予算は、GPU の時間から決め、CPU の時間を足して要件 P-12 の 16.7 ms に入るように、CPU の分（試作の選択の p95 は 1.92 ms 以下）を残す（Issue #489 の 2026-11-14 の決定 6）。予算は参照機で測って決めた定数で、実行中に GPU の時間を読んで変えない。読んで変えると、描くタイルが機械の状態で変わり、不変条件 11 を守れない。選択が予算に当たったら、画面上の誤差の大きいタイルから順に分け、予算に届いたところで止める（試作の選択と同じ）。止めたところのタイルは、誤差の上限（1 画素）を超えたまま描く。超えた誤差（描いたタイルの画面上の誤差の最大）は、§9 の計測で記録する。緩めるのは視点が動いている間だけで、視点が止まったフレームとヘッドレスの描画は、予算によらず上限（1 画素）まで描く（Issue #489 の 2026-11-14 の決定 7）。Issue #482 の決定 2 の上限を守り、八分木（§13.3）と線（§13.4）の止まったときの描き足しと形がそろう。止まった 1 フレームは予算より長くなり、その長さは行 K4 で測る（§9）。描くタイルの集合は、視点と、止まっているかどうかと、予算の定数だけで決まる（不変条件 11）。試作では、ノイズの面はどのタイルの大きさでも予算（プールの置き場所の 3/4）に当たり、打ち切った後も 64² で 19.0〜22.2 ms、128²・256² で 31.1〜36.2 ms かかった。予算の値は、ノイズの面の 64² を 260 × 260 の面で予算を変えて測り、予算・三角形の数・GPU の時間・残った誤差の関係から、行 K4 で決める（§9）
  - **段と選択の実装**（行 K4 の 1 本目、Issue #849）: 型は internal で、`SurfaceLevels`（段とタイルの値）、`SurfaceChoice`（選択）、`SurfaceStitch`（索引の列）、`SurfaceSlice`（面への詰め方）である。描画と公開の API は 2 本目で作る
    - **格子の端**: 段 ℓ は、2^ℓ 番目ごとの頂点と、各軸の最後の頂点を残す。どの段も格子の全体を覆う。セルの数が 64 の倍数でない格子では、端のタイルのセルが 64 より少なくなり、端を越えた頂点は最後の頂点を繰り返す（面積 0 の三角形になる）。索引の列と面の形はどのタイルでも同じである。最上の段は、1 枚のタイルに収まる最初の段である
    - **位置**: x と y の座標は、スケールの空間の差（§3.6）で持つ。有限で、狭義に増えるか減るかし、そうでなければ `ArgumentException` にする
    - **ずれの測り方**: タイルのずれは、同じ x・y での、段の三角形と元の格子の三角形の z の差の最大である。落とした頂点だけでなく、タイルの全体で取る。2 つの面の差は、元の頂点か、段の斜めの辺が元の格子の辺と交わる所で最大になるので、その両方を調べる。等間隔の格子の正方形のセルでは、対角線が元の頂点の上を通るので、頂点だけで足りる。下の段との差を足し合わせず、どの段も元の格子と直接比べる。足し合わせも上限になるが、段が上がるほど緩くなる。ワーカーは元の 64 × 64 セルを 1 度読み、その中で全部の段と比べる。有限な高さどうしの差か傾きが `double` に収まらないときは、ずれを無限大にする（NaN にすると、どの上限とも比べられず、誤差がないものとして扱われる）
    - **縫う三角形のずれ**: 縫った辺の三角形は段の三角形と違うので、段のずれの上限に入らない。そこで、4 つの辺ごとに、縫ったときだけ現れる三角形のずれを別に持つ。段 0 のタイルも、縫った辺ではずれが 0 にならない
    - **縫い方の向き**: 粗い辺の奇数番目の頂点は、最初の行と列では 1 つ前の偶数番目の頂点へ、最後の行と列では 1 つ後の頂点へ寄せる。どの角の組み合わせでも、三角形の斜めの辺はセルの対角線のどちらかになり、辺の途中に頂点が乗らない。全部を 1 つ前へ寄せる形（試作）は、最後の行と列の角で平らな三角形ができ、その 1 セルだけ切り方を変える必要があった
    - **画面上の誤差**: 行列の行を X・W とすると、パネルの x 座標が x = X(p) / W(p) の点 p を d だけ動かした点 q との差は、(X·d − x · W·d) / W(q) にちょうど等しい。タイルの箱を軸の箱で切った範囲で、W の最小と、x の範囲（[−1, 1] に留める）の両端から上限を求める。y も同じで、2 つを合わせた長さを画素にする。Ulrich の ρ = K·δ / D は、ずれの向きによらない上限で、z の向きを画面に投影した長さで決まるこの上限の方が、上から見た面で小さくなる
    - **選択の順**: 最上の段の 1 枚から始め、画面上の誤差が最も大きいタイルから分ける。誤差が同じなら粗い段から、同じ段では番号の大きいタイル（後の行、同じ行では後の列）から分ける。分けると隣と 2 段離れるときは、先に粗い隣を分ける。1 回ずつの分割がどれも段の差の制限を守るので、予算に届いたところでどこで止めても縫える。隣のために分けたタイルも予算に数える。軸の箱かパネルの外のタイルは、描かず、分けず、数えない
    - **縫った辺の誤差**: 縫った辺の誤差が上限を超えるときは、粗い方の隣を分ける。予算のない選択は、これで縫った辺も含めて上限に入る。報告する誤差は、描くタイルの段のずれと、縫った辺のずれの両方の最大である
    - **欠け**（Issue #849 の決定 1）: 角のどれかが有限でないセルは描かない。段のセルが描く範囲と、その下の元のセルが描く範囲が違うときは、段のセルの x・y・z の大きさを画面に写した長さを、そのタイルの誤差に数える。z の大きさは、そのセルの下の有限な高さ全部の範囲である。誤差が上限に入れば、描きすぎるか描き足りない部分は上限より大きくならない。元の 64 × 64 セル以上の大きさのセル（段 6 から上）では、下のブロックを全部見てから欠けを決める。角がブロックの外にあり、1 つのブロックだけでは、セルを描くかどうかも z の範囲も決まらないためである。欠けのないセルのずれは、隣のセルが欠けていても、共有する辺まで含めて測る。誤差を無限大にする形は、欠けが散らばった面で、画面で見えない細かさまで段 0 を描くことになるので採らなかった
    - **高さの基準**: タイルを写すときに引く値は、辺を共有するタイルで同じ値にする。タイルごとに違う基準を引くと、共有する頂点の `float` の丸めが両側で違い、辺に隙間ができる
    - **更新**: ラスタのミップマップの更新の進め方（§3.7 の「更新の進め方」）を、共通の基底 `RowLevels` に移して使う。値が変わると、変わったチャンクの行の段と、その行にかかる最上の段のセルの範囲のタイルを測り直す。スケールが変わると、段の頂点は写し直さず、全部のタイルを測り直す。タイルの値は更新のたびに新しい配列に作るので、更新の間も、選択は前の値で動く。段のメモリは上書きするので、更新の間はタイルを写さない（ラスタと同じ）。捨てると、ワーカーは次の区切りで止まり、段のメモリは仕事の終わりに解放する
    - **計測**（`docs/benchmarks/k4-surface-levels.md`）: 1e8 セルの構築は、ワーカー 15 本で、等間隔が 0.40〜0.46 秒、非等間隔が 0.89〜1.00 秒だった。メモリは元の 34.67 %（段 33.35 %、タイルの値 1.32 %）である。1,920 × 1,080 のオービットで、ノイズの面を 11,904 枚で切る選択は p50 が 1.75〜1.93 ms、p95 が 1.97〜3.24 ms（ほかのプロセスが 4.6〜8.8 コアを使った回）だった
- メッシュ: 三角形をそのまま描く（1e7 三角形まで、LOD なし）。陰影は方向の光 1 つと環境光
  - 行 K0d で次のように決めた（Issue #483 の決定 3、Grill の第 2 巡）。索引つきの三角形のリストで描く
  - 陰影は方向の光 1 つと環境光で、画素ごとの Blinn-Phong を両面に当てる。開いた面は裏も見えるためである。Gouraud は粗いメッシュでハイライトが崩れるので採らない
  - 法線には軸ごとの拡大の逆転置をかける。軸ごとに拡大が違う（§13.8、Issue #470 の決定 10）と、位置と同じ変換をかけた法線は歪むためである。線形の軸では、頂点にはデータの空間の法線を置き、頂点シェーダが定数の対角の逆数 (1/kx, 1/ky, 1/kz)（k は軸の範囲から軸の箱への倍率）を掛けてから正規化する（Issue #490 の 2026-11-14 の決定 7）。ズームとパンで k が変わっても、何も送り直さない（不変条件 2）。Issue #483 の決定 3 は CPU で掛けて渡す形だったが、それでは k が変わるたびに全部の法線を送り直すことになる（5e6 頂点で法線だけでも 20 MB）。法線のない入力は、ワーカーが面積の重みで頂点の法線を作る
  - **頂点の形**（Issue #490 の 2026-11-14 の決定 3、Issue #483 の決定 10）: 1 頂点 24 B（位置の 42 ビット × 3 を詰めた `uint32` × 4 の 16 B、八面体の写像で 2 成分にした法線の `SNORM16` × 2 の 4 B、色の `RGBA8` 4 B）を構造化バッファに置き、頂点シェーダが索引で引く。5e6 頂点で 120,000,000 B で、D3D11 がどの資源にも保証する大きさ 128 MB（`D3D11_REQ_RESOURCE_SIZE_IN_MEGABYTES_EXPRESSION_A_TERM`、2^27 = 134,217,728 B。https://learn.microsoft.com/en-us/windows/win32/direct3d11/overviews-direct3d-11-resources-limits ）に入る。法線を `float3` で持つ 32 B では 160,000,000 B で、これを超える。要件 P-13 は、位置を `float3` にした 20 B の形で測った（24 B の形は行 K5 で測る）。1 つの資源に入る頂点は 134,217,728 / 24 = 5,592,405 個までで、これを超えるメッシュ（三角形ごとに頂点を持つ 1e7 三角形のメッシュは 3e7 頂点）は、頂点を 5,592,405 個以下のバッファに分け、索引の列もバッファごとに分けて、バッファごとに描く（Issue #490 の 2026-11-14 の決定 6）。要件 K-5 の 1e7 三角形を全部、保証の中で描ける。索引の列は 1e7 三角形で 1e7 × 3 × 4 B = 120,000,000 B で、1 つの資源に入る
  - **P-13 は 60 fps**（Issue #490 の 2026-11-14 の決定 1）: 試作（Issue #490）で、1e7 三角形の 2 つのメッシュ（閉じたトーラスに波を足した blob と、z = f(x, y) の格子に波とノイズを足した surface）を 1,920 × 1,080 で回すと、不透明でも WBOIT でも、1 フレームの CPU の時間と GPU の時間の和の p95 は 6.53 ms 以下だった（GPU の p95 は 5.52〜6.30 ms、WBOIT と不透明の差は 0.5 ms 以下）。GPU は P5・P3 の低いクロックで走っていた。メッシュが画面の 5.7〜9.1 % を覆う向きの値で、1 画素に 50〜80 個の三角形があり、時間は三角形と頂点の数で決まる。メッシュが画面の大部分を覆う向き（WBOIT の 2 枚へのブレンドが画素の数に比例して増える）は、行 K5 で測る（§9）
  - **位置は、1 軸 42 ビットの整数**（Issue #483 の決定 10）: スケールの空間の位置を、メッシュの包む箱の角から、軸ごとに 0〜2^42 − 1 の整数で持つ。下の 32 ビットを `uint32` × 3、上の 10 ビットずつを 1 つの `uint32` に置く。フレームの定数には、画面の中央に当たる整数の位置と倍率を渡す。画面の中央は包む箱の外にも出るので、この位置は符号つきの 64 ビットで、上と下の 32 ビットに分けて渡す。頂点シェーダは整数のまま引き、差の符号と大きさを分けてから `float` に直して、倍率を掛ける。負の差を上と下の半分ずつ `float` にして足すと、大きい数どうしの引き算で下の桁が落ちる。ズームとパンで変わるのは定数だけで、頂点ごとの表も、頂点の並びの決まりも要らない
    - 幅 1,920 px の画面で、丸めのずれは最大で、拡大 1e7 倍のとき 1,920 × 1e7 ÷ 2^42 ÷ 2 = 0.0022 px である。1 軸 32 ビットでは 2.2 px、メッシュの角からの `float32` は 1e4 倍で 0.57 px になる（どれも計算）
  - **線形でない軸の法線**（Issue #483 の決定 6）: ワーカーが、スケールの空間の位置を作るときに、法線を軸ごとにスケールの導関数で割り、正規化して置く。頂点シェーダの対角の逆数はそのまま使え、ズームとパンでは何も送り直さない。スケールの種類か引数を変えたときだけ、位置と一緒に作り直す。法線のない入力は、スケールの空間の位置から面積の重みで作る。導関数が 0 か ∞ になる所は極限の向きにし、写せない頂点（log の 0 以下）を持つ三角形は描かない。対角の逆数だけでは、log の軸の 3 桁で最大 70° ずれる（計算）
  - **法線の限界**（Issue #483 の決定 9）: 法線は `SNORM16` × 2 のままなので、軸ごとの拡大率の比だけ丸めが広がる。比 1,000 で約 1.2°、10,000 で約 12° である（計算）。陰影だけが変わり、形と位置は変わらない
  - **箱の外の切り取り**（Issue #483 の決定 7）: 三角形は軸の箱の 6 つの面で切り、内側を描く。切るのは GPU の `SV_ClipDistance` である。拡大で画面よりずっと大きくなり、`float` では画面の中の辺がずれる三角形だけを、CPU が倍精度で切る。どの大きさから切るかと、1 フレームに切る数の上限（不変条件 2）は行 K5 で決める
  - **BVH の大きさ**（Issue #483 の決定 8）: ヒットテストの BVH の葉は三角形 64 個、節点は 32 B で、1e7 三角形の表は約 10 MB（二分木の見積もり）になり、要件 P-8 の 10 % に入る。並べ直した三角形の元の番号（1 個 4 B、1e7 三角形で 40 MB）は P-8 の例外にする

### 13.6 ボリューム

行 K0e で次のように決めた（Issue #484）。

- **描き方は要件 K-6 の 3 つだけ**（決定 1）: 伝達関数のレイマーチ、断面、等値面だけを描き、最大値投影（maximum intensity projection、MIP。Issue #484 の 2026-11-13 の細部のコメント）などは足さない（`.cursor/rules/scope.mdc`）。伝達関数は 1D のテクスチャ
- **データは `R16_UNORM`**（決定 1）: 作るときの最小と最大で正規化した `R16_UNORM` の 3D のテクスチャに置く。512³ の全解像度は 512³ × 2 B = 268,435,456 B（256 MiB）で、`R32_FLOAT` の半分である。刻みは 1/65,535 で、伝達関数を引くのに足りる（Issue #484 の決定 1 の 1/65,536 は誤りで、Issue #484 の 2026-11-13 の細部のコメントで直した）。NaN は `R16_UNORM` に置けないので、符号 65535 を NaN のために取っておく（決定 6）。値に使える符号は 65,535 個で、刻みは 1/65,534 になる。値は、色のスケールの種類（線形・log など）で変換してから、データ全体の最小と最大に割り当てる（決定 10）。変換した値が有限でないもの（log の 0 以下）は、描画のほかの所と同じく欠けとして、NaN の符号に入れる（§4.2 の「有限でない変換の結果」）。最小と最大にも入れない。色の範囲を変えても送り直さず、スケールの種類か引数を変えたときだけ作り直す。データの幅よりずっと狭い範囲では、色が段々に見える
- **ブロック**: 3D のテクスチャをブロックに分けて置く。ブロックは 64³ にゴースト 1 ボクセルを足した 1 辺 66 である（Issue #491 の 2026-11-14 の決定 1。下の「試作で決めたもの」）。小さいブロックはカリングが細かく効くが、ブロックの数とゴーストが増える（Beyer と Hadwiger、SIGGRAPH Asia 2018 コース、https://history.siggraph.org/wp-content/uploads/2025/09/2018-SA_Courses_Beyer_GPU-Based-Large-Scale-Scientific-Visualization.pdf ）。Fogal らは、小さいブロックではゴーストでデータが大きく増え、32³ で 50 % になると書く（LDAV 2013 の発表スライド「Analysis of Ray-Guided Volume Rendering」の Brick Size のノート、https://www.sci.utah.edu/~tfogal/tmp/analysis-ray-guided-vring.pdf ）。ゴーストの幅は書かれていない。ゴーストを含めて 32³ のブロックなら、両側に 2 ボクセルで (32 / 28)³ ≈ 1.49 となり、50 % に近い（推論）。この設計（両側に 1 ボクセル）では、32³ なら 1 辺 34 で (34 / 32)³ ≈ 1.20 で約 20 %、64³ なら 1 辺 66 で (66 / 64)³ ≈ 1.10 で約 10 % 増える。試作（Issue #491）で比べた 2 つの候補のメモリの差の見込みで、測った値もこれに合った（下）。ブロックの境界で補間するためにゴーストを重ねるのは標準である（Beyer・Hadwiger・Pfister、CGF 2015 §5）。幅 1 は補間に要る幅で、原典に値は見つからず推論である（Issue #484 の 2026-11-13 の細部のコメント、Issue #470 の原典の確かめのコメント）。FL11_0 の `Texture3D` は 1 辺 2048 まで（`D3D11_REQ_TEXTURE3D_U_V_OR_W_DIMENSION`）
- **段は CPU が視点から選ぶ**（決定 2、Grill の第 2 巡）: 各軸を 2 つずつ平均した解像度の段を持つ。CPU が視点と切り取り（§13.8）から段を 1 つ選び、画面の中央に近いブロックから順に頼む（行 G9 と同じ）。**1 フレームの中では、全体を同じ段で描く**（決定 4）。段は、箱の外接球に接する近い面でもボクセルが 1 画素以下になるものにする。段の境がないので、継ぎ目の段差も刻みの変わり目もなく、回転では段が変わらない。選ぶ集合は視点（と下の予算）だけで決まり、決定的である（不変条件 11）。ヘッドレスの描画は全部そろうまで待つ。隠れたブロックも送るので、試作で転送が多すぎると分かったときだけ見直す。レイが要るブロックを知らせる方式（Fogal ら 2013）は、頼む集合が前のフレームに依り決定的でないので採らない
  - 段をブロックごとに選ぶ形（決定 2 の初めの形）より、ブロックは noisy 1024³ で約 12 % 増える見積もりで、手前だけが細かい段を要る最悪の場合は約 8 倍、刻みは 2 倍になる。行 K6 でメモリと時間を測る。受け入れられないときは、ブロックごとの段に戻し、隣との差を 1 以下にして、刻みをブロックの面で止める
  - 試作（Issue #491）の転送: 回転の間に、最初のフレームの後で頼んだ量は、512³ で 0 MB、1024³ で p95 2 MB 以下（noisy 1024³ の 64³ で最大 9.32 MB、1 フレーム 4 MB の予算を超えて仮の表示になったフレームは 600 のうち 23）だった。上の見直しの条件には当たらない。隠れたブロックの分だけを分けた量は測っていない
  - **予算に入らないときは粗い段に下げる**（Issue #491 の 2026-11-14 の決定 3）: 選んだ集合（ゴースト込みのブロックの合計）がボリュームのアトラスに当てる予算（§5.2 のキャッシュの予算）に入らないときは、選んだ集合の全部のブロックを 1 段ずつ粗い段に下げ（段 L のブロックを、それを含む段 L + 1 のブロックに替える）、入るまで繰り返す。全部を同じだけ下げるので、選ぶ集合は視点と予算だけで決まり（不変条件 11）、下げても段の境は増えない。いちばん粗い段は 1 ブロック（64³ で 561.5 KB）なので、繰り返しは必ず止まる。ヘッドレスの描画は、下げた集合がそろうまで待って終わる。試作では、noisy 512³ の 64³ の集合（280.8 MB）が 256 MiB のアトラス（496 枠。256 MiB に入る 466 枠（268,435,456 / 574,992 B）を、試作が 3D テクスチャの 1 辺 2,048 の中に 66 の枠を並べた形 31 × 16 × 1 に切り上げた数で、約 272 MiB）に入らず、空いた枠がないまま 600 フレームすべてで仮の表示（祖先のブロック）だった。上の「ヘッドレスの描画は全部そろうまで待つ」だけでは描画が終わらない場合で、この規則で終わる。この場面の集合はどれも段 0 だったので、1 段下げると 4³ = 64 ブロック（64 × 561.5 KB ≈ 35.9 MB）で入る（計算）
- **レイマーチ**（決定 3、Grill の第 2 巡）: 刻みは描く段の 0.5 ボクセルで、不透明度は刻みの長さで補正する。刻みの位置がそろって出る年輪の模様を消すため、レイの始まりを画素の座標のハッシュでずらす。時刻や乱数は使わない（不変条件 11、要件 N-7）。不透明な形の深度でレイを止める。累積した不透明度が 1 − 1/255 に届いたら、レイを打ち切る（決定 5）。切り捨てる色は、8 ビットの出力で最大 1 段である。VTK も同じ値を使う（`vtkVolumeShaderComposer.h`）。Krüger と Westermann（Vis 2003 §2.2–2.3）は値を書いていない。Engel ら 2006 は開けなかったので、確かめる条件から外した
- **NaN**（決定 6・13）: 2D のラスタ（§5.3 の「画像」）と同じく、NaN のボクセルを三線形の重みから外し、残った重みで正規化する。重みが残らない標本だけを透明にする。段の平均も NaN を除き、8 つとも NaN なら NaN にする。全部が NaN のブロックは空として飛ばす。1 ボクセルだけの NaN はほとんど見えない。断面も同じ扱いにし、等値面は NaN の角を持つ格子からは作らない
- **半透明の面との重ね方**（決定 7）: §13.7 の「ボリュームとの重ね方」
- **線形でない軸**（決定 8、要件 K-1）: 軸ごとに、箱の中の位置からボクセルの位置への表を作る。表を引くシェーダは、線形でない軸があるときだけ使うので、線形の軸の時間は変わらない。増える時間は行 K6 で測る
- **不透明度はデータの長さあたり**（決定 9）: 拡大しても、同じ部分の透け方は変わらない
- **1 つのパネルに 1 つ**（決定 11）: 1 つのパネルに 2 つ以上のボリュームの層があれば、描く前の検査で断る。重なりを正しく描くには、2 つを一緒にたどる処理が要る。メッシュとボリュームを一緒に描くときの目標は作らず、行 K6 で時間を測って記録する（決定 12）
- 断面は平面とブロックの交わりを描く。等値面は、ワーカーが元の値から marching cubes で抽出し、メッシュ（§13.5）として描く。元の値から作るので、GPU に置く形式に依らない
- **補間は 8 回の `Load`**（Issue #491 の 2026-11-14 の決定 5）: レイマーチの標本は、アトラスの枠から 8 つのボクセルを `Load` で読み、三線形の重みをシェーダで掛けて求める。sampler の三線形補間は使わない。試作で、同じフレームを別の履歴（ブロックの置かれた枠が違う）で描くと、sampler では毎回画素が変わり（各 24 回で、WARP の 256³ で 12〜564 画素、ハードウェアの 512³ で 86〜4,167 画素）、8 回の `Load` では 24 回とも同じ画像だった（不変条件 11）。sampler の違いは枠によるアトラスの座標の丸めと見込んだが、分けて確かめてはいない。速さ（smooth 512³ 半透明で、64³ は `Load` 12.59〜12.72 ms 対 sampler 14.92〜15.13 ms、32³ は 14.11〜14.53 ms 対 11.89〜12.05 ms）は、実行ごとにクロックが違い、フィルタの差と分けられていない。行 K6 で同じクロックの状態で測り直す（§9）
- 試作（Issue #491）で決めたもの（2026-11-14 の決定 1・2・4）。条件は §9 の「3D の面・メッシュ・ボリューム」
  - **ブロックは 64³**（決定 1）: 段とゴーストを合わせたメモリは、64³ で元のボリュームの 125.3 %（段だけで 114.3 %）、32³ で 137.1 % だった。1024³ のアトラスは 2,652 MB 対 2,861 MB、1 ブロック（ゴースト込み）は 561.5 KB 対 76.8 KB である。速さは条件で勝ち負けが入れ替わり（両方が P0 で走った 4 条件で、32³ は smooth 1024³ 半透明で 23 %、noisy 1024³ 不透明で 9 % 速く、noisy 512³ 半透明で 11 %、noisy 1024³ 半透明で 5 % 遅い）、512³ ではどちらも要件 P-14 に入った。CPU の 1 フレームは 64³ が短い（noisy 1024³ 不透明で 1.2 ms 以下対 3.7 ms）
  - **段とゴーストは要件 P-8 の例外**（決定 2）: 上限は元のボリューム（`R16_UNORM` に置いた段 0）の 125.4 % とする（Issue #491 の 2026-11-14 の決定 6。決定 2 の 125 % を、下の計算の値に合わせた）。64³・ゴースト 1 の計算では、ゴーストで (66 / 64)³ = 1.09671、段で 1 + 1/8 + 1/64 + 1/512 = 1.14258（512³ の 4 段）になり、積は 1.2531（125.3 %）である。1024³ の 5 段では 1.2533、段が限りなく続くときの上限は 1.09671 × 8/7 = 1.2534 である。どれも 125.4 % に入る
  - **P-14 は 30 fps**（決定 4）: 512³ の全条件（場 2 × 伝達関数 2 × 早い打ち切りのしきい値 0.95・0.99 × ブロック 2、各 3 巡）で、GPU の p95 は 10.90〜16.80 ms（64³ では 15.16 ms 以下）、CPU の 1 フレームの p95 は 1.2 ms 以下だった。場が画面の 5.6〜23.6 % を覆う向きの値である。1024³ は P-14 の対象外（要件 K-6 の上限）で、noisy 半透明は 104.9〜110.6 ms で 33.3 ms に入らない。ほかの 1024³ の条件は 11.9〜23.3 ms だった

### 13.7 半透明

密な点と面の半透明は、描く順によらない方法で合成する（要件 K-8）。行 K0d で次のように決めた（Issue #483）。

- **WBOIT**（決定 1）: weighted blended OIT（McGuire と Bavoil 2013、JCGT 2(2)、https://jcgt.org/published/0002/02/09/paper.pdf ）で合成する。不透明の形を描いた後に、半透明の形を深度を書かずに 1 回描く。描く先は accum（`RGBA16F`。ブレンドは `ONE, ONE` で (C·α, α)·w を足す）と revealage（`R8`。`ZERO, ONE_MINUS_SRC_ALPHA`）の 2 枚で、合成の 1 パスで不透明の上に重ねる（同 Listing 3。形式は McGuire のブログ、https://casual-effects.blogspot.com/2015/03/implemented-weighted-blended-order.html ）。メモリは画面に比例し、1 画素 9 B（8 B + 1 B）である
  - 合成が加算なので、八分木の止まったときの描き足し（§13.3、Issue #470 の決定 8）で、半透明の断片をフレームをまたいで足しても、同じ順で一度に描くのと同じ結果になる。不透明の点を足すフレームは、下の決定 4 による
  - 描画先への書き込みとブレンドはプリミティブの投入順に従う（D3D11.3 Functional Spec §4.2、https://microsoft.github.io/DirectX-Specs/d3d/archive/D3D11_3_FunctionalSpec.htm ）。浮動小数点のブレンドは演算の並べ替えが許される（同 §17.5）が、同じデバイスで同じ投入順なら、WARP で結果は決定的になると推論する（Issue #483 の 2026-11-13 の細部のコメント）。試作（Issue #490）では、1e7 三角形の 2 つのメッシュで、同じフレームを別のフレームをはさんで 2 回描いた画像と accum が、WARP でバイトまで同じで、WARP の 2 回の実行でも同じだった
  - 近似なので、重なりの色は正確でなく、形どうしの相互の遮蔽を出せない（Münstermann ら、i3D 2018 §7.1、https://cg.ivd.kit.edu/publications/2018/mboit/Muenstermann2018-MBOIT.pdf ）。論文の重みの式 7〜9 は 0.1 ≤ |z| ≤ 500 と 16 ビットの浮動小数点に合わせて [1e-2, 3e3] に挟む形で、どの式でも、カメラの近くで約 20 層重なると飽和する（McGuire と Bavoil §3.4）。誤差の大きさは下の「重なりの色の誤差」
- **重みは式 10、近い面と遠い面は軸の箱の外接球に合わせる**（Issue #490 の 2026-11-14 の決定 2）: 重みは McGuire と Bavoil の式 10 で、$w(z, \alpha) = \alpha \cdot \max(10^{-2},\ 3 \cdot 10^{3} \cdot (1 - d(z))^{3})$ である。$d(z)$ は深度バッファの値で、同じ論文の式 11 は $d(z) = \dfrac{z_{near} z_{far} / z - z_{far}}{z_{near} - z_{far}}$ で、z も $z_{near}$・$z_{far}$ もカメラの空間の z（負）である。近い面と遠い面を正の距離のまま入れると、|z| = n で d > 1 になる。カメラから近い面と遠い面までの距離を $n$・$f$、点までの距離を $|z|$ とすると $d = \dfrac{f}{f - n}\left(1 - \dfrac{n}{|z|}\right)$ で、D3D11 の透視の変換（`Matrix4x4.CreatePerspectiveFieldOfView`）の深度と同じである。$(1 - d)^{3} \le 1$ なので、上の 3e3 で挟む必要はない
  - 近い面と遠い面は、§13.2 の「行 K1」の深度の面（箱の外接球に接する面。透視では箱の中心から d − √3 と d + √3、Issue #509 の決定 23）をそのまま使い、ここでは決め直さない。WBOIT の d(z) は深度バッファの値なので、深度の検査と同じ面でなければ、重みと検査がずれる。カメラは注視点も距離も持たず、距離はいつも視野角から決まる（§13.8、Issue #509 の決定 4）ので、d − √3 はいつも正で、止める値も余白も要らない。Issue #490 の決定 5 の max(D − r, 0.01 r) は、`SetView` で距離を変えて球の中に入ることを前提にしていたが、その前提が行 K1 でなくなったので取り下げた（Issue #490 の 2026-11-14 の決定 8、PR #542 のレビュー）。正射影では行 K1 の面（中心の前後 √3）で、d は奥行きに比例する。試作は面を球の外に 0.1 ずつ空けた（2.69 と 6.36。行 K1 の面は既定の視野角 π/4 で 2.794 と 6.258）ので、下の誤差は少し違う面での値で、行 K5 が行 K1 の面で測り直す（§9）。2 つの面は箱で決まるので、重みは箱の中の奥行きだけで決まる。これが軸の箱での正規化を兼ね、カメラの距離やデータの単位で色が変わらない。ズームとパンは軸の範囲を変え、カメラを動かさない（§13.8）ので、深度方向の平行移動で色が変わる問題（McGuire と Bavoil §3.4.1）も起きない
  - 式は、論文の JCGT の PDF（https://jcgt.org/published/0002/02/09/paper.pdf 、2014-03-09 に式 7〜10 の誤植を直した版、p.129 の式 10・11）を読み、試作のシェーダ（ブランチ `spike/490-oit` の `Mesh3D.hlsl` の `Weight`）と照らして同じであることを確かめた。試作の 2 つの面（2.69 と 6.36）で、|z| = 4.0 と 4.6 の層は d = 0.567 と 0.719、$(1 - d)^{3}$ = 0.081 と 0.022 で、重みの比は約 3.7 になる。式 7 では同じ 2 層の比は $(4.6 / 4.0)^{2} \approx 1.3$ で、手前の層を重く数えるほど、並べた over に近づく
- **重なりの色の誤差**（Issue #490 の 2026-11-14 の決定 4）: 方式は WBOIT のままとし、式 10 で次の誤差がある。試作（Issue #490）は、半透明のパスで GPU が作った断片を全部取り込み、CPU で画素ごとに奥から並べて白の背景に over で重ねた参照と、GPU の WBOIT を ΔE00（CIEDE2000）で比べた。1e7 三角形、不透明度 0.5、1,920 × 1,080、ハードウェア、オービットの 4 フレームを合わせた値である

  | メッシュ・画素 | 式 10 の p99 | 式 10 の max | 式 7 の p99 | 重みなしの p99 | 並べない over の p99 |
  | --- | --- | --- | --- | --- | --- |
  | blob（閉じた形。覆った 476,928 画素のすべてが 2 層以上） | 5.48 | 10.85 | 8.35 | 9.15 | 13.24 |
  | surface の 2 層以上の画素（覆った 714,388 画素の 40.9 %） | 7.49 | 27.46 | 12.70 | 14.55 | 24.12 |
  | surface の覆った画素すべて | 5.00 | 27.46 | 7.87 | 8.98 | — |

  - 1 層の画素は 8 ビットの丸めの範囲（ΔE00 1 以下）に入る。surface はノイズで格子に折れ目が多くでき、層の p99 は 15、最大は 145 だった。式 10 の p99 は、並べない over の p99 の 3〜4 割である。GPU の WBOIT と、同じ断片から倍精度で計算した WBOIT の差（`RGBA16F`・`R8`・ブレンドの丸め）は、p99 で 1.29 以下、max で 2.10 だった。`R8` の revealage は 0.5 をそのまま持てない（127.5 / 255）ので、1 層の画素でも 8 ビットで 1 段変わることがある
- **不透明度のチャネルを持つ層は全部を OIT に通す**（決定 2、Grill の第 2 巡）: 不透明度のチャネル（要件 K-2）を持つ層は、α = 1 の点も含めて全部を WBOIT で描く。その層の中では、半透明を累積した後に、描き足し（§13.3）で手前に不透明の点が足されても、結果は描く順に依らない。代わりに、その層の不透明の点の隠し方も近似になる
- **不透明を足したフレームは WBOIT を描き直す**（決定 4、PR #494 のレビュー）: 層をまたぐと、決定 2 では足りない。たとえば層 A が不透明度のチャネルを持たない不透明の点（深度を書く）、層 B が決定 2 で全部を WBOIT に通す点のとき、止まった後に A の点が足されても、B の半透明の断片は前のフレームで accum と revealage に足されていて、新しい深度で取り除かれない。一度に描けば、A の点の後ろの B の断片は深度の検査で捨てられる。そこで、描き足し（§13.3）で不透明の点を足したフレームは、WBOIT の 2 枚を捨てて、半透明の層を描き直す。止まった後に不透明の点を足すフレームの数は限られる。これで、結果は描き足しのフレームの分け方に依らない（不変条件 11）。どの層も WBOIT に通す形は、不透明の層の隠し方まで近似になるので採らない
- 試作（Issue #490）の P-13 の値は §13.5 の「メッシュ」、条件は §9 の「3D の面・メッシュ・ボリューム」
- **ボリュームとの重ね方**（Issue #484 の決定 7）: WBOIT のパスで、半透明の断片のいちばん近い深度といちばん遠い深度を、`R32G32_FLOAT` の 1 枚に MIN のブレンドで残す（z と −z、1 画素 8 B、1,920 × 1,080 で約 17 MB）。レイマーチはその後に 1 回走り、ボリュームを、近い深度より手前、2 つの深度の間、遠い深度より奥の 3 つに分ける。間の部分は、平均の深度の 1 つの断片として WBOIT に入れる。面が 1 層なら正確で、2 層以上は近似である
  - 乱数の 4,000 本のレイの計算（面の不透明度 0.5）で、正しい順に重ねた色との ΔE00 は、2 層で平均 2.1・p99 15 だった。ボリュームをいつも面の手前に重ねる形（VTK の既定）は平均 8.9・p99 38 である。行 K6 で、描いた画像の ΔE00 と時間を確かめる
  - MIN は順によらないので、描き足しの分け方で結果は変わらない（不変条件 11）。描き足しで半透明の点を足したフレームは、レイマーチをやり直す

### 13.8 インタラクション

- **ズームとパン**（Issue #470 の決定 10）: ホイール、ドラッグのパン、`SetView` は x・y・z の軸の範囲を変える。軸の箱は画面に固定し、箱の外のデータは切り取る。2D と同じ `ViewRange`（`long` の原点、要件 R-6 の精度）・履歴・リンクの意味になり、目盛りは新しい範囲で引き直す（§6.2）
- **カメラ**: 回転（オービット。ターンテーブルで、上方向の軸を固定）と決まった視点は、カメラを動かす。注視点はいつも軸の箱の中心で、カメラの距離はいつも視野角から、軸の箱が画面に収まるように決める（Issue #470 の決定 16、Issue #509 の決定 4）。カメラの値（`Camera3D`、§13.2 の「行 K1」）は注視点も距離も持たないので、利用者の操作でも `SetView` でも、距離だけを変えることはない。`SetView` で視野角を変えれば、距離はその視野角から決め直す
- **矩形ズーム**（決定 11）: 3D には置かない。画面の矩形は奥行きが決まらず、どの軸をどう狭めるかが一意でない。ホイール、パン、軸ごとの制限、`SetView` で足りる。画面の矩形による選択（要件 K-7、下）はこれと別である
- ヒットテスト: カメラからのレイを、点群は八分木、面はタイル、メッシュは BVH で引く。点群は全部の点から、行 K1 の小さい道と同じく画面の距離で最も近い点（d + 0.5 画素の中で行の小さい方）を探し、目標は要件 P-16（§13.3 の「K-7 のレイのヒットテスト」、Issue #477 の決定 9・26）。行 K1 の小さい道の層は、下の「行 K1 のヒットテスト」で答え、八分木のレイは行 K2 で作る
- **行 K1 の操作**（Issue #509 の決定 6）: 既定の割り当て（§6.5）に、3D のパネルの項目を足す。3D のパネルの場所は `Panel | Panel3D`（`HitAreaKind.Panel3D` を足す。注釈の `Panel | Annotation` と同じ形で、`Panel` を名指す項目にも合う）にし、3D の項目を表の 2D の同じ入力の項目より前に置く
  - 左ドラッグ（`Panel3D`）: ターンテーブルの回転（新しい組み込みのツール `OrbitTool`）。ポインタの横の移動がパネルの幅の分で方位角を π、縦の移動がパネルの高さの分で仰角を π 動かす（HyperPlot が決めた値）。向きは matplotlib v3.10.0 の `azel` の回し方と同じ「掴んで回す」で、右へのドラッグで方位角が減り、上へのドラッグで仰角が減る（`axes3d.py` 1582〜1585 行の `delev = -(dy/h)*180`・`dazim = -(dx/w)*180`。matplotlib の dy は上が正。Issue #509 の決定 28）。画面の下が正の画素の差 (dx, dy) では、方位角 −= π · dx / 幅、仰角 += π · dy / 高さ である。v3.10.0 の既定の回し方は `arcball` で、ターンテーブルに当たるのが `azel` である。仰角は [−π/2, π/2] に留め、方位角は留めない（gl-plot3d 0ae1280 の `camera.js` 28〜34 行と turntable-camera-controller 4a1e57d の `turntable.js` 53 行と同じ）。ビューの操作の API に `Rotate(PanelId panel, Vector2 pixels)` を足し、ツールはそれを呼ぶ
  - 右ドラッグと中ドラッグ（`Panel3D`）: 範囲のパン（`PanTool`）。画面の右と上の向きを箱の座標に戻し、その x・y・z の成分の割合で各軸の範囲を動かす（matplotlib の `drag_pan` と同じ考え、`axes3d.py` 1658〜1670 行）。`Pan(panel, pixels, axes)` が 3D のパネルでこの写し方をする。3D のパネルに矩形ズームはない（Issue #470 の決定 11）ので、`RectangleZoomTool` は 3D のパネルで `Ignored` を返し、`ZoomToRect` は 3D のパネルに `ArgumentException` を投げる
  - ホイールとピンチ（パネル）: x・y・z の範囲を同じ倍率で、箱の中心を中心に拡大・縮小する（matplotlib のズームも 3 軸を同じ倍率で、`axes3d.py` 1628〜1631 行）。`ZoomAt` の画素の位置は 3D のパネルでは使わない。カーソルの下の点へ寄せないのは、奥行きが決まらないためである（Issue #470 の決定 11 と同じ問題）。2 本指のスクロールは上のパン
  - 軸の帯の上のホイールとドラッグ: その軸だけを動かす。`HitAreaKind.AxisZ` と `ViewAxes.Z` を足す。3D の軸の帯は、その軸の目盛りのラベルと軸のタイトルの矩形（オーバーレイに描く位置）である。`ViewAxes.All` と `HitAreaKind.Axes`・`All` は新しい値を含む
  - 決まった視点: キー `1`・`2`・`3`・`4` を、上（仰角 π/2、方位角 −π/2）・前（仰角 0、方位角 −π/2）・横（仰角 0、方位角 0）・等角（`Camera3D.Default` の角）に割り当てる（`ViewCommand.ViewTop`・`ViewFront`・`ViewSide`・`ViewIsometric` を足す）。射影は変えない。2D のパネルでは使わず、表の次の項目に回る。行き先の方位角は、決まった角に 2πk を足した角のうち今の方位角に最も近いもので、その値で持つ（方位角は正規化しない、決定 12。Issue #509 の決定 29）
  - 左ダブルクリックと `Home`: 全体表示。3D のパネルでは、範囲を仕様の domain に、カメラを仕様の `Camera` に戻す
  - カメラの補間（Issue #509 の決定 29）: 決まった視点、全体表示、戻る・進むは、2D の範囲と同じく `ZoomAnimation` で補間する（§6.2 の「アニメーション」）。仰角と視野角は値をそのまま補間し、方位角は行き先との差から 2πk を除いた (−π, π] の短い向きに回す。補間の終わりには、行き先の値そのもの（履歴の項目の値、仕様の `Camera` の値）を置く。見た目は短い向きの角と同じで、履歴とリンクの等しさは値そのもので比べる。透視と正射影の間では、正射影を視野角 0 として視野角をまっすぐ補間し、補間の終わり（正射影から始めるときは始まり）でだけ正射影にする（Issue #509 の決定 36）。視野角のしきい値は置かない。§13.2 の「クリップ空間への行列」の形は、視野角をいくら小さくしても誤差が増えず、視野角 0 で正射影と同じ行列になるので、早く替える理由がない。3,840 × 2,160 で、箱の角の画素は、視野角 θ の透視と正射影で 268 · θ 画素だけ違う（θ が 0.01 以下のとき。θ = 1e-6 で 2.7e-4 画素。Issue #839）
  - 3D のパネルの `PixelToView`・`ViewToPixel`（`ToolContext` と `PlotEngine`、§6.5）: どちらも `ArgumentException` を投げる（`ZoomToRect`・`Rotate` の取り違えと同じ）。行 K1 の組み込みのツールは 3D のパネルでこの口を使わない（ホバーはヒットの画素を使い、注釈と計測は 3D で `Ignored`）。3D の画素と値の口（z を受ける写しと、レイを返す口）は、3D の注釈を作る行で決める（Issue #509 の決定 27・38）
  - 矢印と `Plus`・`Minus`: 矢印はパネルの大きさの `KeyPanFraction` のドラッグと同じパン、`Plus`・`Minus` はホイールと同じく箱の中心で拡大・縮小する
  - 3D のパネルで、`SelectionTool` と `MeasureTool` は `Ignored` を返す（3D の選択は行 K7）。`HoverTool` は、3D のパネルではヒットの印とツールチップを描き、十字線は描かない（データの軸に沿った画面の線がない）
- **行 K1 の履歴とリンク**（Issue #509 の決定 7）: カメラも履歴の 1 項目に入れる。回転のドラッグは `BeginGesture` から `EndGesture` までで 1 つ、決まった視点は 1 つで、戻る操作で視点も戻る。履歴の 1 項目は、3D のパネルでは x・y・z の範囲とカメラを持つ。3D のパネルどうしのリンクは、カメラも共有する（matplotlib の `shareview`、`axes3d.py` 88〜151 行）。`LinkKinds` に `ViewZ` と `Camera` を足し、`View` は `ViewX | ViewY | ViewZ | Camera` にする。2D と 3D のパネルの間で写すのは範囲（x と y）だけで、z とカメラは相手がないので写さない。範囲を写す条件（スケールの種類とカテゴリの並び、§6.4）は 2D と同じである
- **行 K1 のヒットテスト**（Issue #509 の決定 8）: 131,072 行以下の 3D の層は、画素の並び（点と、線の頂点）を全部調べる（行 R3a の CPU の道と同じ形、§6.3）。行 K1 の記録には画素がない（GPU が行列を当てる）ので、フレームが `Vector3` を作る同じ走査で、各行の画素の位置も倍精度の行列（透視の割り算を含む）で求め、層ごとに持つ（1 層 8 B × 131,072 = 1 MB、Issue #509 の決定 25、PR #520 のレビュー）。`HitTest` は写さず、この並びを調べるだけなので、費用は行 R3a の CPU の道と同じ O(層の行の数) の走査で、要件 P-5 の見積もりも同じ形になる。増えるフレームの時間は、§9 の「行 K1」の項目で測る。`HitTest` のたびに写す形（1 層 0.3〜0.5 ms と推定、層が増えると P-5 の 1 ms を超えうる）と、ビューが変わった後の最初の `HitTest` で写す形（最初のホバーが遅れる）は採らなかった。3D のパネルでは、`HitMode` の `X` も `XY` と同じく、半径の中で画面の距離が最も近い点（線では頂点）を答える（画面の x がデータの x に沿わない）。最も近い距離 d から d + 0.5 画素までの候補では元の行の小さい方を答える（Issue #471 の決定 16 と同じ式）。深度で隠れた点にも答える。`SeriesHit` に `Z`（その層の z のデータの単位。2D の層のヒットでは NaN）を、init のプロパティ `public double Z { get; init; } = double.NaN;` で足す（不変条件 12 の例外の欄、Issue #337 の決定 11。位置の引数にしないのは、今のコンストラクタを変えないため。Issue #509 の決定 30）。描かなかった点（有限でない値）には答えない。八分木のレイのヒットテストは行 K2 である
- **行 K1c と K1d の境**（Issue #509 の決定 55）: 行 K1c では、仕様のカメラと全体の範囲をそのまま描く。3D のパネルの上の `HitArea` は `Figure` を返し、2D の道具は当たらない。`ViewToPixel`・`PixelToView`・`SetView`・`Select`・計測は `ArgumentException` で断り、ズーム・パン・リンク・ヒットテストは何もしない。行 K1d がビューとカメラを持たせるとき、この断りを `PanelView3D` と 3D の道具に替える
- **行 K1 の残りの決定**（Issue #509 の決定 34〜41、2026-12-22）: 箱の外の切り取り、箱の縦横比、正射影の大きさは §13.2 の「行 K1」、射影の間の補間は上の「カメラの補間」に書いた。ほかは次のとおりで、行 K1c と K1d で作る
  - 目盛り（決定 37）: パネルの大きさだけで選び、カメラの向きでは変えない。nice の範囲もカメラによらない。投影で縮んでラベルが重なるときは、ラベルだけを間引く
  - 注釈と 2D のマーク（決定 38）: 行 K1 では作らない。注釈を置いた 3D の仕様は、描く前の検査で断る
  - ファセット（決定 39）: `Scales = Free` は z もパネルごとに変える。`FreeX` と `FreeY` では z は共通である。カメラは全部のパネルで共有する
  - 層のテクスチャに深度も残す仕組みは行 K2 で作る。`GeomFrame`・`IGeom` の z の口は、独自の Geom を 3D で描く行で作り、それまで独自の Geom の層は 3D で断る（決定 40）
  - 3D の選択（要件 K-7）と、カーソルと選択の 2D と 3D の間のリンクは行 K7 で作る（Issue #477 の決定 22・27、Issue #509 の決定 41）
- 選択: 画面上の矩形と投げ縄を、点の投影で判定する。選択の述語（§6.4）として持ち、2D のプロットとリンクできる（要件 K-7）。行 K0a の試作は選択を測っていない。選択の時間は行 K7 で測る（Issue #477 の決定 12）
