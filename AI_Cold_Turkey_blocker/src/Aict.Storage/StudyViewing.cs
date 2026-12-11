using System.Collections.Immutable;
using Aict.Core;
using Microsoft.Data.Sqlite;

namespace Aict.Storage;

public sealed partial class ActivityRepository {
    static long StudyViewingCutoff()=>DateTimeOffset.UtcNow.AddDays(-8).ToUnixTimeMilliseconds();

    static void InitializeStudyViewing(SqliteConnection connection){
        using var command=connection.CreateCommand();
        command.CommandText="""
            CREATE TABLE IF NOT EXISTS study_viewing (
                end_ms INTEGER PRIMARY KEY,
                start_ms INTEGER NOT NULL CHECK (start_ms >= 0 AND start_ms < end_ms)
            );
            """;
        command.ExecuteNonQuery();
    }

    public void AddStudyViewing(IEnumerable<ActivityFrame> frames){
        var intervals=new List<StudyViewingInterval>();
        foreach(var frame in frames){
            var slice=frame.Slice;
            if(!frame.StudyViewing || !slice.ObservationKnown || !slice.Foreground || slice.SessionLocked || slice.Suspended)continue;
            long start=slice.StartUtc.ToUnixTimeMilliseconds();
            long end=(slice.StartUtc+slice.Duration).ToUnixTimeMilliseconds();
            if(end<=start)continue;
            if(intervals.Count>0 && intervals[^1].EndMs==start)intervals[^1]=intervals[^1] with {EndMs=end};
            else intervals.Add(new(start,end));
        }
        if(intervals.Count==0)return;
        lock(gate){
            using var connection=Open();
            using var transaction=connection.BeginTransaction();
            using var insert=connection.CreateCommand();
            insert.Transaction=transaction;
            insert.CommandText="INSERT OR IGNORE INTO study_viewing (end_ms,start_ms) VALUES ($end,$start);";
            var endParameter=insert.Parameters.Add("$end",SqliteType.Integer);
            var startParameter=insert.Parameters.Add("$start",SqliteType.Integer);
            foreach(var interval in intervals){
                endParameter.Value=interval.EndMs;
                startParameter.Value=interval.StartMs;
                insert.ExecuteNonQuery();
            }
            using var prune=connection.CreateCommand();
            prune.Transaction=transaction;
            prune.CommandText="DELETE FROM study_viewing WHERE end_ms <= $cutoff;";
            prune.Parameters.AddWithValue("$cutoff",StudyViewingCutoff());
            prune.ExecuteNonQuery();
            transaction.Commit();
        }
    }

    public ImmutableArray<StudyViewingInterval> ReadStudyViewing(long after){
        lock(gate){
            using var connection=Open();
            using var command=connection.CreateCommand();
            command.CommandText="SELECT start_ms,end_ms FROM study_viewing WHERE end_ms > $after ORDER BY end_ms LIMIT 4096;";
            command.Parameters.AddWithValue("$after",Math.Max(after,StudyViewingCutoff()));
            using var reader=command.ExecuteReader();
            var intervals=ImmutableArray.CreateBuilder<StudyViewingInterval>();
            while(reader.Read())intervals.Add(new(reader.GetInt64(0),reader.GetInt64(1)));
            return intervals.ToImmutable();
        }
    }
}
