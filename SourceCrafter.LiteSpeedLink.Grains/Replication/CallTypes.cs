namespace SourceCrafter.LiteSpeedLink.Replication;

public enum CallStatus : byte { Ok, Failed, NotLeader, Electing, Retry, Pending, Expired }

public enum AdmissionKind : byte { Execute, Duplicate, Parked, Rejected }

public readonly record struct CallRequest<TKey>(ulong ClientId, TKey Key, long Seq, long ClientAck, bool Durable);

// Duplicate y Rejected son ya la respuesta; Execute pide ejecutar el handler y llamar a Record; Parked espera al hueco.
public readonly record struct Admission(
    AdmissionKind Kind, long Ticket, long StartTerm, long Timestamp, CallStatus Status, ReadOnlyMemory<byte> Result, long Watermark, int LeaderHint, int RetryAfterMs);

public readonly record struct Publication(long Ticket, CallStatus Status, ReadOnlyMemory<byte> Result, long Watermark, int LeaderHint, int RetryAfterMs);
