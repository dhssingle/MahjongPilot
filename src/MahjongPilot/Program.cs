using System.ComponentModel;
using System.Drawing;
using System.Drawing.Imaging;
using MahjongPilot;
using MahjongPilot.Capture;
using MahjongPilot.Recognition;
using MahjongPilot.Solver;

if (args.Length == 0 || args is ["--help"] or ["-h"])
{
    Console.WriteLine("""
        MahjongPilot
          capture <board.png>
          recognize <board.png> [--theme THEME] [--style STYLE] [--mode MODE]
          play [--dry-run] [--activate | --no-activate] [--timeout-seconds N]
               [--theme THEME] [--style STYLE] [--mode MODE]
               [--max-moves N] [--backtracks N] [--restarts N] [--hints] [--shuffle] [--second-chance]
          classic --layout NAME|KEY [...] [--repeat N] [options]
          classic (--difficulty easy|medium|hard|expert | --expert) [--layout NAME|KEY|NUMBER ...]
               [--repeat N] [--strict-order] [--output DIR] [--resume] [--second-chance]
               [--theme THEME] [--style STYLE] [--backtracks N] [--restarts N]
          classic --list [--difficulty easy|medium|hard|expert] [--layout ...] [--repeat N]
          daily (--all-unfinished | --date YYYY-MM-DD) [--dry-run]
               [--activate | --no-activate] [--timeout-seconds N] [--output DIR]
               [--theme THEME] [--style STYLE] [--max-moves N] [--backtracks N] [--restarts N] [--hints] [--mc-assist]
          eval-mc (--image <board.png> --date YYYY-MM-DD --mode MODE | --dir <folder> | --month YYYY-MM [--mode MODE] [--pure-vision-sim])
               [--theme THEME] [--style STYLE]

        THEME: auto, tranquility, underwater, autumn-glade, cosmos
        STYLE: standard (default), auto, large
        MODE: auto, classic, daily-classic, golden-tiles, lightning-tiles, match-attack, score-attack
        HOTKEYS: F8 pauses or resumes, Esc stops.
        """);
    return 0;
}

using var cancellation = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    cancellation.Cancel();
};
var token = cancellation.Token;

try
{
    if (args is ["capture", var output])
    {
        var desktop = new WindowsDesktop();
        var window = desktop.WaitForGame(TimeSpan.FromSeconds(10), token);
        using var image = desktop.Capture(window);
        using var stream = new FileStream(output, FileMode.CreateNew, FileAccess.Write);
        image.Save(stream, ImageFormat.Png);
        return 0;
    }
    if (args is ["recognize", var input, .. var switches])
    {
        var settings = Settings.Parse(switches);
        using var screenshot = new Bitmap(input);
        var image = new PixelImage(screenshot);
        TileReader.Prefetch(settings.Theme, settings.Style);
        var hud = new HudReader().Read(image, settings.Mode, token)
            ?? throw new InvalidOperationException("Could not recognize a Mahjong HUD in this screenshot.");
        var board = new BoardReader().Read(image, hud.Board, settings.Theme, settings.Style, token, hud.ThemeSampleY, hud.Counters);
        Report.Print(hud, board, MovePlanner.Find(board, hud.Mode, token, hud.Counters));
        return board.Faces.Length > 0 ? 0 : 2;
    }
    if (args is ["daily", .. var dailyArgs])
        return DailyCommand.Run(dailyArgs, Console.Out, Console.Error, token);
    if (args is ["eval-mc", .. var evalArgs])
        return McEvalCommand.Run(evalArgs, Console.Out, Console.Error, token);
    if (args is ["classic", .. var classicArgs])
        return ClassicCommand.Run(classicArgs, token);
    if (args is ["play", .. var options])
    {
        var settings = Settings.Parse(options, defaultActivate: true);
        var desktop = new WindowsDesktop();
        var window = desktop.WaitForGame(TimeSpan.FromSeconds(settings.TimeoutSeconds), token, activate: settings.Activate);
        if (settings.DryRun)
            return new GamePlayer(desktop, window, settings, token).Run();
        Console.Error.WriteLine("F8 pauses or resumes, Esc stops.");
        using var control = new RunControl(Console.Error, token);
        return new GamePlayer(desktop, window, settings, token, control).Run();
    }

    throw new ArgumentException("Unknown command. Run MahjongPilot --help.");
}
catch (OperationCanceledException)
{
    Console.Error.WriteLine("Cancelled.");
    return 130;
}
catch (Exception error) when (error is ArgumentException or InvalidOperationException or IOException or Win32Exception
    or System.Runtime.InteropServices.ExternalException)
{
    Console.Error.WriteLine(error.Message);
    return 2;
}
