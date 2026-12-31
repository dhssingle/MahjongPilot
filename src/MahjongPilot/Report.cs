using System.Text.Json;
using MahjongPilot.Recognition;
using MahjongPilot.Solver;

namespace MahjongPilot;

internal static class Report
{
    public static void Print(Hud hud, BoardView board, Move[] moves)
    {
        var report = new BoardReport(hud.Mode.ToString(), board.Theme.ToString(), hud.Remaining, hud.Matches,
            hud.Score, hud.Progress, hud.Target, hud.Counters, board.TileWidth,
            board.Faces.Select(face => new ReportFace(face.Bounds.X, face.Bounds.Y, face.Bounds.Width, face.Bounds.Height,
                face.Kind.ToString(), face.Available, face.Rank, face.Name, face.Lightning)).ToArray(),
            moves.Select(move => new ReportMove(new(move.A.X, move.A.Y), new(move.B.X, move.B.Y),
                Math.Round(move.Distance, 4), move.Special)).ToArray());
        Console.WriteLine(JsonSerializer.Serialize(report, ReportJson.Default.BoardReport));
    }
}
