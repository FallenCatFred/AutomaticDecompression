using Ookii.Dialogs.Wpf;                   // VistaFolderBrowserDialog
using SharpCompress.Archives;              // IArchive, ArchiveFactory
using SharpCompress.Common;                // ExtractionOptions, ArchiveEncoding
using SharpCompress.Readers;               // ReaderOptions
using System;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;

// 別名避免 SearchOption 衝突
using VBFileSystem = Microsoft.VisualBasic.FileIO.FileSystem;
using VBRecycleOption = Microsoft.VisualBasic.FileIO.RecycleOption;
using VBUiOption = Microsoft.VisualBasic.FileIO.UIOption;
// 明確使用 WPF 的 MessageBox
using WpfMessageBox = System.Windows.MessageBox;

namespace AutomaticDecompression
{
    public partial class MainWindow : Window
    {
        private readonly ObservableCollection<FolderRow> _rows = new();

        // 需要的壓縮格式
        private static readonly string[] _archiveExts = new[] { ".rar", ".zip" };

        public MainWindow()
        {
            InitializeComponent();
            dg.ItemsSource = _rows;

            // 使用 Big5/GBK/SJIS/韓文等需要註冊 CodePages
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        }

        private void btnBrowse_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new VistaFolderBrowserDialog
            {
                Description = "選擇根資料夾（會掃描其所有子資料夾）",
                UseDescriptionForTitle = true
            };
            if (dlg.ShowDialog(this) == true)
            {
                txtRoot.Text = dlg.SelectedPath;
                ResetUI();
            }
        }

        private void ResetUI()
        {
            _rows.Clear();
            btnExtract.IsEnabled = false;
            lblStatus.Text = "";
            pb.Value = 0;
            txtProgress.Text = "";
        }

        private async void btnScan_Click(object sender, RoutedEventArgs e)
        {
            var root = txtRoot.Text;
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
            {
                WpfMessageBox.Show("請先選擇有效的根資料夾。");
                return;
            }

            btnScan.IsEnabled = false;
            btnExtract.IsEnabled = false;
            lblStatus.Text = "掃描中…";
            _rows.Clear();

            int totalArchives = 0;

            await Task.Run(() =>
            {
                foreach (var dir in Directory.EnumerateDirectories(root, "*", System.IO.SearchOption.AllDirectories))
                {
                    var archives = Directory.EnumerateFiles(dir, "*", System.IO.SearchOption.TopDirectoryOnly)
                                            .Where(f => _archiveExts.Contains(Path.GetExtension(f), StringComparer.OrdinalIgnoreCase))
                                            .ToList();
                    if (archives.Count > 0)
                    {
                        totalArchives += archives.Count;

                        Dispatcher.Invoke(() =>
                        {
                            _rows.Add(new FolderRow
                            {
                                FolderPath = dir,
                                FolderName = Path.GetFileName(dir),
                                ArchiveFiles = archives,
                                ArchiveCount = archives.Count,
                                Status = "待解壓"
                            });
                        });
                    }
                }
            });

            lblStatus.Text = $"掃描完成：找到 {totalArchives} 個壓縮檔（{_rows.Count} 個子資料夾含壓縮檔）。";
            btnScan.IsEnabled = true;
            btnExtract.IsEnabled = _rows.Count > 0;
        }

        private async void btnExtract_Click(object sender, RoutedEventArgs e)
        {
            if (_rows.Count == 0)
            {
                WpfMessageBox.Show("無可處理的項目。");
                return;
            }

            btnExtract.IsEnabled = false;
            btnScan.IsEnabled = false;
            pb.Value = 0;
            txtProgress.Text = "";
            lblStatus.Text = "開始解壓縮…";

            // ⬇⬇⬇ 先在 UI 執行緒抓取使用者選擇的編碼（可能為 null = Auto）
            var selectedEncoding = GetSelectedEncoding();

            int total = _rows.Sum(r => r.ArchiveCount);
            int done = 0;

            foreach (var row in _rows)
            {
                row.Status = "解壓中…";
                dg.Items.Refresh();

                foreach (var archivePath in row.ArchiveFiles.ToList())
                {
                    string errorMsg = "";
                    // ⬇⬇⬇ 把 selectedEncoding 傳進去，避免背景緒去碰 UI
                    bool ok = await Task.Run(() => ExtractOneArchive(archivePath, row.FolderPath, selectedEncoding, out errorMsg));
                    done++;

                    Dispatcher.Invoke(() =>
                    {
                        pb.Value = 100.0 * done / Math.Max(1, total);
                        txtProgress.Text = $"{done}/{total}";
                        row.Status = ok ? "解壓完成（持續中…）" : $"失敗：{Path.GetFileName(archivePath)}";
                        dg.Items.Refresh();
                        if (!ok) lblStatus.Text = errorMsg;
                    });
                }

                row.Status = "完成";
                dg.Items.Refresh();
            }

            lblStatus.Text = "全部處理完成。";
            btnScan.IsEnabled = true;
            btnExtract.IsEnabled = _rows.Sum(r => r.ArchiveCount) > 0;
        }

        // =========================
        // 只為了「檔名正確」的核心邏輯
        // =========================
        private bool ExtractOneArchive(string archivePath, string targetDir, Encoding? preselected, out string message)
        {
            message = "";
            try
            {
                var ro = BuildReaderOptionsForArchive(archivePath, preselected);

                using (var archive = ArchiveFactory.Open(archivePath, ro))
                {
                    foreach (var entry in archive.Entries.Where(e => !e.IsDirectory))
                    {
                        var safeRelative = SanitizeRelativePath(entry.Key);
                        if (string.IsNullOrWhiteSpace(safeRelative))
                            continue;

                        var destPath = SafeCombine(targetDir, safeRelative);
                        if (destPath is null)
                            continue;

                        Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);

                        entry.WriteToFile(destPath, new ExtractionOptions
                        {
                            ExtractFullPath = false,
                            Overwrite = true,
                            PreserveFileTime = true
                        });
                    }
                }

                System.Threading.Thread.Sleep(100);
                SafeRecycle(archivePath);
                return true;
            }
            catch (InvalidFormatException ife)
            {
                message = $"格式不支援或檔案損毀：{Path.GetFileName(archivePath)}。詳細：{ife.Message}";
                return false;
            }
            catch (CryptographicException)
            {
                message = $"檔案受密碼保護：{Path.GetFileName(archivePath)}（已跳過）";
                return false;
            }
            catch (UnauthorizedAccessException ua)
            {
                message = $"沒有寫入權限：{Path.GetFileName(archivePath)}。資料夾：{targetDir}。詳細：{ua.Message}";
                return false;
            }
            catch (IOException io)
            {
                message = $"I/O 錯誤：{Path.GetFileName(archivePath)}。詳細：{io.Message}";
                return false;
            }
            catch (Exception ex)
            {
                message = $"解壓失敗：{Path.GetFileName(archivePath)}。詳細：{ex.Message}";
                return false;
            }
        }


        // —— 最小幅度檔名清理：把非法字元替換成全形近似、移除路徑頭尾斜線、去掉尾端點/空白 ——
        //   只清理每個 segment（資料夾或檔名），不碰內容與結構
        private string SanitizeRelativePath(string entryKey)
        {
            // 正規化為 / 分隔，移除首尾斜線
            var normalized = entryKey.Replace('\\', '/').Trim('/');
            if (string.IsNullOrWhiteSpace(normalized))
                return "";

            var parts = normalized.Split('/');
            for (int i = 0; i < parts.Length; i++)
            {
                var name = parts[i];

                // 去掉尾端點/空白（Windows 檔名禁止）
                name = name.TrimEnd('.', ' ');

                // 替換非法字元
                var invalid = Path.GetInvalidFileNameChars();
                var sb = new StringBuilder(name.Length);
                foreach (var ch in name)
                {
                    if (invalid.Contains(ch))
                    {
                        // 常見對應（盡量不改語意）
                        sb.Append(ch switch
                        {
                            ':' => '：',
                            '*' => '＊',
                            '?' => '？',
                            '"' => '＂',
                            '<' => '＜',
                            '>' => '＞',
                            '|' => '｜',
                            _ => '﹍' // 其他用全形底線
                        });
                    }
                    else
                    {
                        sb.Append(ch);
                    }
                }

                name = sb.ToString();
                if (string.IsNullOrWhiteSpace(name)) name = "_";
                parts[i] = name;
            }

            return string.Join(Path.DirectorySeparatorChar, parts);
        }

        // —— 防止路徑穿越（..），確保最終輸出仍在 targetDir 之下 ——
        private string? SafeCombine(string baseDir, string relativePath)
        {
            var full = Path.GetFullPath(Path.Combine(baseDir, relativePath));
            var baseFull = Path.GetFullPath(baseDir);

            // 僅允許 baseDir 作為前綴（同槽同根）
            if (!full.StartsWith(baseFull, StringComparison.OrdinalIgnoreCase))
                return null;

            return full;
        }


        // 依下拉選擇取得指定編碼；Auto 回傳 null（代表要自動偵測）
        private Encoding? GetSelectedEncoding()
        {
            var item = cbEncoding.SelectedItem as System.Windows.Controls.ComboBoxItem;
            var tag = (item?.Tag?.ToString() ?? "").ToLowerInvariant();
            return tag switch
            {
                "950" => Encoding.GetEncoding(950),  // Big5
                "936" => Encoding.GetEncoding(936),  // GBK
                "932" => Encoding.GetEncoding(932),  // Shift-JIS
                "949" => Encoding.GetEncoding(949),  // Korean
                "utf8" => new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false),
                _ => null // auto
            };
        }

        // Auto：用常見編碼打開一次，計「�」(U+FFFD) 次數，挑亂碼最少的
        private Encoding AutoDetectEncoding(string archivePath)
        {
            var candidates = new[]
            {
                new UTF8Encoding(false, false),
                Encoding.GetEncoding(950),  // Big5
                Encoding.GetEncoding(936),  // GBK
                Encoding.GetEncoding(932),  // SJIS
                Encoding.GetEncoding(949)   // Korean
            };

            Encoding best = candidates[0];
            int bestScore = int.MaxValue;

            foreach (var enc in candidates)
            {
                try
                {
                    int score = EvaluateEncodingScore(archivePath, enc);
                    if (score < bestScore)
                    {
                        bestScore = score;
                        best = enc;
                        if (score == 0) break; // 完美無亂碼
                    }
                }
                catch
                {
                    // 某些格式＋編碼嘗試可能丟例外，忽略改下一個
                }
            }
            return best;
        }

        // 用指定編碼開一次，只看 entry 名稱；計算「�」數量作為分數
        private int EvaluateEncodingScore(string archivePath, Encoding enc)
        {
            var ro = new ReaderOptions
            {
                ArchiveEncoding = new ArchiveEncoding
                {
                    Default = enc   // ← 只需要 Default
                }
            };

            using var archive = ArchiveFactory.Open(archivePath, ro);
            int score = 0;

            foreach (var e in archive.Entries.Where(x => !x.IsDirectory))
            {
                var key = e.Key;
                if (string.IsNullOrEmpty(key)) continue;
                score += key.Count(ch => ch == '\uFFFD'); // replacement char
            }
            return score;
        }

        // 根據選擇或 Auto 偵測，建 ReaderOptions（只設定編碼）
        private ReaderOptions BuildReaderOptionsForArchive(string archivePath, Encoding? preselected)
        {
            // 若 UI 沒選（Auto），才做自動偵測；這裡都在背景緒，不會碰 UI
            var enc = preselected ?? AutoDetectEncoding(archivePath);

            return new ReaderOptions
            {
                ArchiveEncoding = new ArchiveEncoding
                {
                    Default = enc!
                }
            };
        }
        private void SafeRecycle(string filePath, int retry = 3, int delayMs = 200)
        {
            for (int i = 0; i < retry; i++)
            {
                try
                {
                    if (File.Exists(filePath))
                    {
                        VBFileSystem.DeleteFile(
                            filePath,
                            VBUiOption.OnlyErrorDialogs,
                            VBRecycleOption.SendToRecycleBin
                        );
                    }
                    return;
                }
                catch (IOException)
                {
                    System.Threading.Thread.Sleep(delayMs);
                }
                catch
                {
                    throw;
                }
            }
        }
    }

    public class FolderRow
    {
        public string FolderPath { get; set; } = "";
        public string FolderName { get; set; } = "";
        public int ArchiveCount { get; set; }
        public string Status { get; set; } = "";
        public System.Collections.Generic.List<string> ArchiveFiles { get; set; } = new();
    }
}
