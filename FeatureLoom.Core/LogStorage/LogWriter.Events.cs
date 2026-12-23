using System;
using System.Collections.Generic;
using System.IO;
using FeatureLoom.Logging;
using FeatureLoom.MessageFlow;

namespace FeatureLoom.LogStorage;

// Segment events (see SegmentEvents): notifications about completed maintenance operations on closed segments.
public sealed partial class LogWriter
{
    private readonly Sender<LogSegmentEvent> segmentEvents = new Sender<LogSegmentEvent>();

    /// <summary>
    /// Sends a <see cref="LogSegmentEvent"/> after each maintenance operation on a closed segment: compression, index compression,
    /// recompaction, deletion or archiving by retention. Use it e.g. to upload archived segments to remote storage, or to run a script.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Events are sent synchronously by the thread running the maintenance pass (the automatic maintenance or
    /// <see cref="RunMaintenanceAsync"/>), after the operation completed and outside the writer's locks, so handlers may call the writer.
    /// The pass waits for the handlers (and <see cref="Dispose"/> waits for the automatic pass); connect a queue (e.g. <c>QueueForwarder</c>)
    /// to decouple slow work. Exceptions of handlers are logged and never fail the maintenance.
    /// </para>
    /// <para>
    /// Delivery is at most once: an event is lost if the process ends between the operation and the event, and files of an archive move that
    /// is completed later (after a failure or a crash) are not reported again. Consumers that must not miss data (e.g. moving archived
    /// segments to remote storage) should process all segment files found in the folder, using the event as a trigger. Archived segments need
    /// the archive's <c>schema.def</c>, <c>types.map</c> and <c>handles.tbl</c> to be read; leave these files in the archive folder (they are
    /// updated on archiving) and copy them along.
    /// </para>
    /// </remarks>
    public IMessageSource<LogSegmentEvent> SegmentEvents => segmentEvents;

    private bool HasSegmentEventSinks => !segmentEvents.NoConnectedSinks;

    // Lists the segment's files in folder and sends the event; never throws.
    private void SendSegmentEvent(LogSegmentEventKind kind, uint sequence, string folder, IReadOnlyList<string> files = null)
    {
        if (!HasSegmentEventSinks) return;
        try
        {
            if (files == null)
            {
                var found = System.IO.Directory.GetFiles(folder, LogSegmentFiles.GetAllFilesSearchPattern(sequence));
                var list = new List<string>(found.Length);
                foreach (var file in found)
                {
                    if (!file.EndsWith(LogCompressedSegment.TempExtension, StringComparison.Ordinal)) list.Add(file);
                }
                list.Sort(StringComparer.Ordinal);
                files = list;
            }
            segmentEvents.Send(new LogSegmentEvent(kind, sequence, directory, folder, files, DateTime.UtcNow));
        }
        catch (Exception e)
        {
            OptLog.ERROR()?.Build($"Handling the {kind} event of log segment {sequence} in '{directory}' failed.", e);
        }
    }
}
