using FolderFrame.Util;
using System.IO;
using System.Windows;
using System.Windows.Threading;

namespace FolderFrame.Core
{
    /// <summary>Owns the folder windows: creates them at start, adds/removes folders, keeps them alive.</summary>
    public class FolderController
    {
        public readonly List<FolderWindow> Windows = new();
        public readonly RegistryHelper Settings = new("FolderFrame");
        private bool _visible = true;
        private DispatcherTimer? _overlapTimer;

        public OpenTrigger DefaultOpenTrigger
        {
            get => int.TryParse(Settings.ReadKeyValueRoot("DefaultOpenTrigger")?.ToString(), out int v) ? (OpenTrigger)Math.Clamp(v, 0, 2) : OpenTrigger.Hover;
            set => Settings.WriteToRegistryRoot("DefaultOpenTrigger", ((int)value).ToString());
        }

        public void LoadAll()
        {
            // The same folder saved twice would show two stacked icons: keep the most recently
            // saved entry and drop the rest
            foreach (var group in FolderConfig.LoadAll().GroupBy(c => c.FolderKey))
            {
                var ordered = group.OrderByDescending(c => c.SavedAt).ToList();
                foreach (var duplicate in ordered.Skip(1))
                {
                    AppLogger.Log($"[FolderController] Removing duplicate entry {duplicate.Id} for '{duplicate.Folder}'.");
                    duplicate.Delete();
                }
                CreateWindow(ordered[0]);
            }
            AppLogger.Log($"[FolderController] Loaded {Windows.Count} folder(s).");
        }

        private FolderWindow? CreateWindow(FolderConfig config)
        {
            try
            {
                var window = new FolderWindow(config, this);
                Windows.Add(window);
                if (_visible) window.Show();
                return window;
            }
            catch (Exception ex)
            {
                AppLogger.Log($"[FolderController] Could not create window for '{config.Folder}': {ex}");
                return null;
            }
        }

        /// <summary>Adds a folder icon for <paramref name="folderPath"/> near the centre of the primary screen.</summary>
        public void AddFolder(string folderPath)
        {
            if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath)) return;

            var existing = Windows.FirstOrDefault(w => string.Equals(w.Config.Folder.TrimEnd('\\'), folderPath.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase));
            if (existing != null)
            {
                existing.Open();
                return;
            }

            var area = SystemParameters.WorkArea;
            var primaryWork = System.Windows.Forms.Screen.PrimaryScreen?.WorkingArea ?? System.Drawing.Rectangle.Empty;
            double sysScale = 1.0;
            try
            {
                uint dpi = Interop.GetDpiForSystem();
                if (dpi > 0) sysScale = dpi / 96.0;
            }
            catch { }

            var config = new FolderConfig
            {
                Folder = folderPath,
                OpenTrigger = DefaultOpenTrigger,
                PosX = area.Left + area.Width / 2 - FolderWindow.IconWidth / 2,
                PosY = area.Top + area.Height / 3,
                RefScale = sysScale,
                RefWorkLeft = primaryWork.Left,
                RefWorkTop = primaryWork.Top,
                RefWorkWidth = primaryWork.Width,
                RefWorkHeight = primaryWork.Height,
            };
            config.Save();
            var window = CreateWindow(config);
            window?.ResolveOverlap();
        }

        public void RemoveFolder(FolderWindow window)
        {
            window.Config.Delete();
            Windows.Remove(window);
            window.Close();
        }

        public void ApplyOpenTriggerToAll(OpenTrigger trigger)
        {
            foreach (var w in Windows)
            {
                w.Config.OpenTrigger = trigger;
                w.Config.Save();
            }
        }

        public void SaveAll()
        {
            // Config holds the position the user chose; where the window happens to be now may be a
            // temporary spot Windows picked after a screen change
            foreach (var w in Windows.ToList())
            {
                w.Config.Save();
            }
        }

        public void CollapseAll()
        {
            foreach (var w in Windows) w.Collapse(instant: true);
        }

        public void ToggleVisibility()
        {
            _visible = !_visible;
            foreach (var w in Windows)
            {
                if (_visible) w.Show();
                else
                {
                    w.Collapse(instant: true);
                    w.Hide();
                }
            }
        }

        /// <summary>
        /// Puts every icon back at its saved place and below other apps (after display or session
        /// changes); recreates windows whose handle died.
        /// </summary>
        public void RefreshWindows()
        {
            foreach (var w in Windows.ToList())
            {
                if (!w.IsHandleAlive)
                {
                    AppLogger.Log($"[FolderController] Window for '{w.Config.DisplayTitle}' is gone; recreating.");
                    Windows.Remove(w);
                    try { w.Close(); } catch { }
                    CreateWindow(w.Config);
                    continue;
                }
                if (_visible && !w.IsVisible) w.Show();
                if (w.ComputeTargetPlacement() is { } p)
                    w.EnsureCollapsedPixelSize(p.Scale, p.Width, p.Height, "refresh");
            }
            ResolveTemporaryOverlaps("refresh");
        }

        /// <summary>Debounces overlap resolution after WM_DPICHANGED across multiple windows.</summary>
        public void ScheduleOverlapResolution()
        {
            if (_overlapTimer == null)
            {
                _overlapTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(60) };
                _overlapTimer.Tick += (_, _) =>
                {
                    _overlapTimer.Stop();
                    ResolveTemporaryOverlaps("display scale changed");
                };
            }
            _overlapTimer.Stop();
            _overlapTimer.Start();
        }

        /// <summary>
        /// Places collapsed icons at their target positions and separates any that overlap
        /// (e.g. when display scaling increases on a virtual/remote desktop), without touching saved positions.
        /// </summary>
        public void ResolveTemporaryOverlaps(string reason)
        {
            if (!_visible) return;

            var placements = new List<FolderWindow.TargetIconPlacement>();
            foreach (var w in Windows)
            {
                if (!w.IsVisible || !w.IsLoaded) continue;
                var p = w.ComputeTargetPlacement();
                if (p != null) placements.Add(p.Value);
            }
            if (placements.Count == 0) return;

            foreach (var group in placements.GroupBy(p => p.Work))
            {
                var work = group.Key;
                var items = group.ToList();
                if (items.Count == 1)
                {
                    var only = items[0];
                    only.Window.EnsureCollapsedPixelSize(only.Scale, only.Width, only.Height, reason);
                    only.Window.MoveCollapsedToPx(only.X, only.Y, reason, only.Temporary);
                    continue;
                }

                int n = items.Count;
                int[] xs = new int[n];
                int[] ys = new int[n];
                int[] ws = new int[n];
                int[] hs = new int[n];
                for (int i = 0; i < n; i++)
                {
                    xs[i] = items[i].X;
                    ys[i] = items[i].Y;
                    ws[i] = items[i].Width;
                    hs[i] = items[i].Height;
                }

                double avgScale = items.Average(p => p.Scale);
                int gap = Math.Max(4, (int)Math.Round(6 * avgScale));

                // 1. Horizontal row relaxation: keeps side-by-side icons in their original left-to-right order
                bool[] usedH = new bool[n];
                for (int i = 0; i < n; i++)
                {
                    if (usedH[i]) continue;
                    var cluster = new List<int> { i };
                    usedH[i] = true;
                    double cy = ys[i] + hs[i] / 2.0;
                    for (int j = i + 1; j < n; j++)
                    {
                        if (usedH[j]) continue;
                        double cyj = ys[j] + hs[j] / 2.0;
                        if (Math.Abs(cy - cyj) < Math.Min(hs[i], hs[j]) * 0.45)
                        {
                            cluster.Add(j);
                            usedH[j] = true;
                        }
                    }
                    if (cluster.Count <= 1) continue;

                    cluster.Sort((a, b) => xs[a].CompareTo(xs[b]));
                    int[] candX = cluster.Select(idx => xs[idx]).ToArray();
                    for (int k = 1; k < cluster.Count; k++)
                    {
                        int minX = candX[k - 1] + ws[cluster[k - 1]] + gap;
                        if (candX[k] < minX) candX[k] = minX;
                    }
                    int lastIdx = cluster[^1];
                    int maxLastX = Math.Max(work.Left, work.Right - ws[lastIdx]);
                    if (candX[^1] > maxLastX) candX[^1] = maxLastX;

                    for (int k = cluster.Count - 2; k >= 0; k--)
                    {
                        int maxX = candX[k + 1] - gap - ws[cluster[k]];
                        if (candX[k] > maxX) candX[k] = maxX;
                    }

                    bool fitsRow = candX[0] >= work.Left;
                    for (int k = 1; fitsRow && k < cluster.Count; k++)
                    {
                        if (candX[k - 1] + ws[cluster[k - 1]] + gap > candX[k]) fitsRow = false;
                    }
                    if (fitsRow)
                    {
                        for (int k = 0; k < cluster.Count; k++) xs[cluster[k]] = candX[k];
                    }
                }

                // 2. Vertical column relaxation for vertically stacked icons that still overlap
                bool[] usedV = new bool[n];
                for (int i = 0; i < n; i++)
                {
                    if (usedV[i]) continue;
                    var cluster = new List<int> { i };
                    usedV[i] = true;
                    double cx = xs[i] + ws[i] / 2.0;
                    for (int j = i + 1; j < n; j++)
                    {
                        if (usedV[j]) continue;
                        double cxj = xs[j] + ws[j] / 2.0;
                        if (Math.Abs(cx - cxj) < Math.Min(ws[i], ws[j]) * 0.45)
                        {
                            cluster.Add(j);
                            usedV[j] = true;
                        }
                    }
                    if (cluster.Count <= 1) continue;

                    cluster.Sort((a, b) => ys[a].CompareTo(ys[b]));
                    int[] candY = cluster.Select(idx => ys[idx]).ToArray();
                    for (int k = 1; k < cluster.Count; k++)
                    {
                        int minY = candY[k - 1] + hs[cluster[k - 1]] + gap;
                        if (candY[k] < minY) candY[k] = minY;
                    }
                    int lastIdx = cluster[^1];
                    int maxLastY = Math.Max(work.Top, work.Bottom - hs[lastIdx]);
                    if (candY[^1] > maxLastY) candY[^1] = maxLastY;

                    for (int k = cluster.Count - 2; k >= 0; k--)
                    {
                        int maxY = candY[k + 1] - gap - hs[cluster[k]];
                        if (candY[k] > maxY) candY[k] = maxY;
                    }

                    bool fitsCol = candY[0] >= work.Top;
                    for (int k = 1; fitsCol && k < cluster.Count; k++)
                    {
                        if (candY[k - 1] + hs[cluster[k - 1]] + gap > candY[k]) fitsCol = false;
                    }
                    if (fitsCol)
                    {
                        for (int k = 0; k < cluster.Count; k++) ys[cluster[k]] = candY[k];
                    }
                }

                // 3. 2D fallback for any remaining overlap
                var placed = new List<System.Drawing.Rectangle>(n);
                var order = Enumerable.Range(0, n).OrderBy(idx => ys[idx]).ThenBy(idx => xs[idx]).ToList();
                foreach (int idx in order)
                {
                    int x = Math.Clamp(xs[idx], work.Left, Math.Max(work.Left, work.Right - ws[idx]));
                    int y = Math.Clamp(ys[idx], work.Top, Math.Max(work.Top, work.Bottom - hs[idx]));
                    int w = ws[idx], h = hs[idx];

                    bool Collides(int cx, int cy)
                    {
                        if (cx < work.Left || cy < work.Top || cx + w > work.Right || cy + h > work.Bottom) return true;
                        var r = new System.Drawing.Rectangle(cx - gap, cy - gap, w + 2 * gap, h + 2 * gap);
                        foreach (var pRect in placed)
                        {
                            if (r.IntersectsWith(pRect)) return true;
                        }
                        return false;
                    }

                    if (Collides(x, y))
                    {
                        int step = Math.Max(8, w / 4);
                        bool found = false;
                        for (int ring = 1; ring <= 80 && !found; ring++)
                        {
                            int best = int.MaxValue, bestX = x, bestY = y;
                            for (int dx = -ring; dx <= ring; dx++)
                            {
                                for (int dy = -ring; dy <= ring; dy++)
                                {
                                    if (Math.Abs(dx) != ring && Math.Abs(dy) != ring) continue;
                                    int cx = x + dx * step, cy = y + dy * step;
                                    if (Collides(cx, cy)) continue;
                                    int dist = dx * dx + dy * dy;
                                    if (dist < best) { best = dist; bestX = cx; bestY = cy; }
                                }
                            }
                            if (best != int.MaxValue)
                            {
                                x = bestX;
                                y = bestY;
                                found = true;
                            }
                        }
                    }

                    placed.Add(new System.Drawing.Rectangle(x, y, w, h));
                    xs[idx] = x;
                    ys[idx] = y;
                }

                for (int i = 0; i < n; i++)
                {
                    items[i].Window.EnsureCollapsedPixelSize(items[i].Scale, ws[i], hs[i], reason);
                    items[i].Window.MoveCollapsedToPx(xs[i], ys[i], reason, items[i].Temporary);
                }
            }
        }

        /// <summary>
        /// Re-places every collapsed icon just above the desktop. Called whenever another window
        /// becomes the foreground one: after Show desktop (Win+D) the desktop is raised over normal
        /// windows, and without this the folders stayed hidden under it.
        /// </summary>
        public void KeepAllAboveDesktop()
        {
            if (!_visible) return;
            foreach (var w in Windows) w.KeepBehind();
        }

    }
}
