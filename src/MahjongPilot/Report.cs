using System.Text.Json;
using MahjongPilot.Recognition;
using MahjongPilot.Solver;

namespace MahjongPilot;

internal static class Report
{
    public static void Print(Hud hud, BoardView board, Move[] moves)
    {
        var report = new
        {
            Mode = hud.Mode.ToString(),
            Theme = board.Theme.ToString(),
            hud.Remaining,
            hud.Matches,
            hud.Score,
            hud.Progress,
            hud.Target,
            hud.Counters,
            board.TileWidth,
            Faces = board.Faces.Select(face => new { face.Bounds.X, face.Bounds.Y,
                face.Bounds.Width, face.Bounds.Height, Kind = face.Kind.ToString(), face.Available, face.Rank, face.Name, face.Lightning }),
            Moves = moves.Select(move => new { First = new { move.A.X, move.A.Y },
                Second = new { move.B.X, move.B.Y }, Distance = Math.Round(move.Distance, 4), move.Special })
        };
        Console.WriteLine(JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
    }
}
