namespace SharpClaw.Code.Telemetry.Abstractions;

/// <summary>Signals that a subscriber fell behind the retained events and must resynchronize.</summary>
public sealed class RuntimeEventStreamGapException() : Exception("The event stream exceeded its retention window. Reload session state and reconnect.");
