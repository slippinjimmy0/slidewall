using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Media.Imaging;

namespace SlideWall;

/// <summary>
/// Turns uploaded presentations into one PNG per slide (plus small JPG thumbnails) by
/// driving PowerPoint in the background. One deck at a time, on its own STA thread.
/// </summary>
public sealed class Converter
{
    static readonly TimeSpan Timeout = TimeSpan.FromMinutes(8);

    readonly Store _store;
    readonly Func<int> _targetWidth;
    readonly BlockingCollection<string> _queue = new();
    readonly Timer _hangCheck;
    DateTime? _jobStartedUtc;
    bool _weStartedPowerPoint;

    public string? CurrentDeckId { get; private set; }

    public Converter(Store store, Func<int> targetWidth)
    {
        _store = store;
        _targetWidth = targetWidth;
        var t = new Thread(Loop) { IsBackground = true, Name = "Converter" };
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        _hangCheck = new Timer(_ => CheckForHang(), null, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30));
    }

    public void Enqueue(string deckId)
    {
        _store.Update(s =>
        {
            var d = s.Decks.FirstOrDefault(x => x.Id == deckId);
            if (d != null) { d.Status = "queued"; d.Error = null; }
        });
        _queue.Add(deckId);
    }

    /// <summary>Pick up anything that was waiting when the app last stopped.</summary>
    public void ResumePending()
    {
        foreach (var d in _store.Snapshot().Decks.Where(d => d.Status is "queued" or "converting"))
            Enqueue(d.Id);
    }

    void Loop()
    {
        foreach (var id in _queue.GetConsumingEnumerable())
        {
            try { Process(id); }
            catch (Exception ex) { Log.Error($"Conversion loop error for {id}", ex); }
        }
    }

    void Process(string id)
    {
        var deck = _store.Snapshot().Decks.FirstOrDefault(d => d.Id == id);
        if (deck == null) return;
        int version = deck.NextVersion;
        string source = Path.Combine(_store.DeckDir(id), deck.SourceFile);
        string outDir = _store.SlidesDir(id, version);

        SetDeck(id, d => { d.Status = "converting"; d.Error = null; });
        Log.Info($"Converting \"{deck.Name}\" ({deck.OriginalFileName})");
        var sw = Stopwatch.StartNew();
        try
        {
            if (!File.Exists(source)) throw new FileNotFoundException("The uploaded file is missing. Please upload it again.");
            if (Directory.Exists(outDir)) Directory.Delete(outDir, true);
            Directory.CreateDirectory(outDir);

            CurrentDeckId = id;
            _jobStartedUtc = DateTime.UtcNow;
            int count = ExportSlides(source, outDir, _targetWidth());
            if (count == 0) throw new InvalidOperationException("The presentation has no visible slides.");
            MakeThumbnails(outDir, count);

            bool stillExists = false;
            _store.Update(s =>
            {
                var d = s.Decks.FirstOrDefault(x => x.Id == id);
                if (d == null) return;
                stillExists = true;
                d.Version = version;
                d.SlideCount = count;
                d.NextVersion = Math.Max(d.NextVersion, version + 1);
                d.UpdatedUtc = DateTime.UtcNow;
                // A newer upload may already be waiting in the queue; leave it marked as queued.
                if (d.Status == "converting") d.Status = "ready";
            });
            if (!stillExists) { TryDelete(_store.DeckDir(id)); return; }
            CleanUpOldVersions(id);
            Log.Info($"Converted \"{deck.Name}\": {count} slides in {sw.Elapsed.TotalSeconds:0}s");
        }
        catch (Exception ex)
        {
            Log.Error($"Converting \"{deck.Name}\" failed", ex);
            TryDelete(outDir);
            SetDeck(id, d =>
            {
                d.Status = "error";
                d.Error = Friendly(ex);
                d.NextVersion = Math.Max(d.NextVersion, version + 1);
            });
        }
        finally
        {
            CurrentDeckId = null;
            _jobStartedUtc = null;
        }
    }

    void SetDeck(string id, Action<Deck> change) =>
        _store.Update(s => { var d = s.Decks.FirstOrDefault(x => x.Id == id); if (d != null) change(d); });

    void CleanUpOldVersions(string id)
    {
        var deck = _store.Snapshot().Decks.FirstOrDefault(d => d.Id == id);
        if (deck == null) return;
        var dir = _store.DeckDir(id);
        // Give the player windows a moment to move off the old images first.
        Thread.Sleep(3000);
        foreach (var sub in Directory.GetDirectories(dir, "v*"))
            if (Path.GetFileName(sub) != "v" + deck.Version) TryDelete(sub);
        foreach (var f in Directory.GetFiles(dir, "source*"))
            if (Path.GetFileName(f) != deck.SourceFile)
                try { File.Delete(f); } catch { }
    }

    int ExportSlides(string source, string outDir, int width)
    {
        Type type = Type.GetTypeFromProgID("PowerPoint.Application")
            ?? throw new InvalidOperationException("PowerPoint is not installed on this computer.");

        _weStartedPowerPoint = System.Diagnostics.Process.GetProcessesByName("POWERPNT").Length == 0;
        dynamic? app = null, pres = null;
        try
        {
            app = Activator.CreateInstance(type)!;
            // ReadOnly, Untitled = false, WithWindow = false (stays invisible).
            pres = Retry(() => app.Presentations.Open(source, -1, 0, 0));
            float slideW = (float)pres.PageSetup.SlideWidth;
            float slideH = (float)pres.PageSetup.SlideHeight;
            int height = (int)Math.Round(width * slideH / slideW);

            int total = (int)pres.Slides.Count;
            int exported = 0;
            for (int i = 1; i <= total; i++)
            {
                dynamic slide = pres.Slides.Item(i);
                try
                {
                    if ((int)slide.SlideShowTransition.Hidden == -1) continue; // hidden slide
                    exported++;
                    string file = Path.Combine(outDir, $"{exported:D3}.png");
                    Retry(() => { slide.Export(file, "PNG", width, height); return 0; });
                }
                finally { Marshal.FinalReleaseComObject(slide); }
            }
            return exported;
        }
        finally
        {
            if (pres != null)
            {
                try { pres.Close(); } catch { }
                try { Marshal.FinalReleaseComObject(pres); } catch { }
            }
            if (app != null)
            {
                // Only close PowerPoint if we opened it and nobody (e.g. a meeting) is using it.
                try { if (_weStartedPowerPoint && (int)app.Presentations.Count == 0) app.Quit(); } catch { }
                try { Marshal.FinalReleaseComObject(app); } catch { }
            }
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
    }

    /// <summary>PowerPoint sometimes rejects calls while it's busy; wait and try again.</summary>
    static T Retry<T>(Func<T> call)
    {
        for (int attempt = 1; ; attempt++)
        {
            try { return call(); }
            catch (COMException ex) when (attempt < 10 && (uint)ex.HResult is 0x80010001 or 0x8001010A)
            {
                Thread.Sleep(500 * attempt);
            }
        }
    }

    internal static void MakeThumbnails(string outDir, int count)
    {
        var thumbDir = Path.Combine(outDir, "thumbs");
        Directory.CreateDirectory(thumbDir);
        for (int n = 1; n <= count; n++)
        {
            var img = new BitmapImage();
            img.BeginInit();
            img.UriSource = new Uri(Path.Combine(outDir, $"{n:D3}.png"));
            img.CacheOption = BitmapCacheOption.OnLoad;
            img.DecodePixelWidth = 480;
            img.EndInit();
            img.Freeze();
            var enc = new JpegBitmapEncoder { QualityLevel = 85 };
            enc.Frames.Add(BitmapFrame.Create(img));
            using var fs = File.Create(Path.Combine(thumbDir, $"{n:D3}.jpg"));
            enc.Save(fs);
        }
    }

    void CheckForHang()
    {
        var started = _jobStartedUtc;
        if (started == null || DateTime.UtcNow - started < Timeout) return;
        if (!_weStartedPowerPoint)
        {
            Log.Error("Conversion is taking very long, but PowerPoint was already open (maybe in a meeting), so it was left alone.");
            _jobStartedUtc = DateTime.UtcNow; // check again later
            return;
        }
        Log.Error("Conversion appears stuck (PowerPoint may be showing a dialog). Closing PowerPoint.");
        foreach (var p in System.Diagnostics.Process.GetProcessesByName("POWERPNT"))
            try { p.Kill(); } catch { }
        _jobStartedUtc = null;
    }

    static string Friendly(Exception ex) => ex switch
    {
        COMException c when (uint)c.HResult == 0x800706BA || (uint)c.HResult == 0x80010108 =>
            "PowerPoint stopped responding while converting. Try again; if it keeps happening, open PowerPoint on the display PC once to clear any sign-in or activation prompts.",
        COMException => "PowerPoint could not open this file. Make sure it opens normally in PowerPoint and isn't password protected.",
        _ => ex.Message,
    };

    static void TryDelete(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
    }
}
