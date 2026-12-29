using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using FeatureLoom.Synchronization;

namespace FeatureLoom.LogStorage;

/// <summary>Merges multiple logs by timestamp at query time.</summary>
/// <remarks>
/// Each log is queried with the same <see cref="LogQuery"/> (including <see cref="LogQuery.Limit"/>, which also bounds the merged result).
/// Field filters address field indices, so they should only be used if all readers share the same field layout.
/// Entries with equal timestamps keep the order of the readers.
/// </remarks>
public sealed class MultiLogReader
{
	private readonly ILogReader[] readers;

	/// <summary>Creates a merging reader over <paramref name="readers"/>.</summary>
	public MultiLogReader(IEnumerable<ILogReader> readers)
	{
		if (readers == null) throw new ArgumentNullException(nameof(readers));
		this.readers = new List<ILogReader>(readers).ToArray();
		foreach (var reader in this.readers)
		{
			if (reader == null) throw new ArgumentException("Readers must not be null.", nameof(readers));
		}
	}

	private const int MinBatchSizePerLog = 16;

	/// <summary>
	/// Reads the next batch of entries of type <typeparamref name="T"/> from all logs, merged by timestamp.
	/// Start without <paramref name="continuation"/>, then pass <see cref="MultiLogBatch{T}.Continuation"/> of the previous batch
	/// together with the same query.
	/// </summary>
	/// <remarks>
	/// Works like <see cref="ILogReader.ReadBatchAsync"/> with one position per log. Entries that a log gets later with an older timestamp
	/// than those already returned are not lost, but appear in a later batch, so the order is only guaranteed within a batch then.
	/// Every batch starts new reads in all logs: with many logs, use large batches (or a stream where available).
	/// </remarks>
	/// <param name="query">Filter criteria; not modified; null for all entries. <see cref="LogQuery.Limit"/> is the maximum batch size (default: 1000).</param>
	/// <param name="continuation">Positions returned by the previous batch; null for the first one.</param>
	/// <param name="cancellationToken">Cancels the call.</param>
	/// <exception cref="ArgumentException"><see cref="LogQuery.Limit"/> is not positive, or the number of positions differs from the number of logs.</exception>
	public async Task<MultiLogBatch<T>> ReadBatchAsync<T>(LogQuery query = null, IReadOnlyList<LogEntryId> continuation = null, CancellationToken cancellationToken = default)
	{
		int batchSize = LogReader.GetBatchSize(query);
		if (continuation != null && continuation.Count != readers.Length) throw new ArgumentException("One position per log is required.", nameof(continuation));
		if (readers.Length == 0) return new MultiLogBatch<T>(Array.Empty<LogEntry<T>>(), Array.Empty<LogEntryId>(), false);

		var logQuery = query?.Clone() ?? new LogQuery();
		bool reverse = logQuery.Reverse;
		// Entries read but not needed are read again by the next call, so each log only provides its share at a time.
		int share = Math.Min(batchSize, Math.Max(MinBatchSizePerLog, batchSize / readers.Length));
		var batches = new LogBatch<T>[readers.Length];
		var consumed = new int[readers.Length];
		for (int i = 0; i < readers.Length; i++)
		{
			logQuery.Limit = share;
			batches[i] = await readers[i].ReadBatchAsync<T>(logQuery, continuation?[i], cancellationToken).ConfiguredAwait();
		}

		var merged = new List<LogEntry<T>>();
		while (merged.Count < batchSize)
		{
			int best = -1;
			for (int i = 0; i < batches.Length; i++)
			{
				// The next entry of every log must be known to pick the first one.
				while (consumed[i] == batches[i].Entries.Count && batches[i].HasMore)
				{
					logQuery.Limit = Math.Min(share, batchSize - merged.Count);
					batches[i] = await readers[i].ReadBatchAsync<T>(logQuery, batches[i].Continuation, cancellationToken).ConfiguredAwait();
					consumed[i] = 0;
				}
				if (consumed[i] == batches[i].Entries.Count) continue;
				if (best < 0) { best = i; continue; }
				var candidate = batches[i].Entries[consumed[i]].Info.Timestamp;
				var current = batches[best].Entries[consumed[best]].Info.Timestamp;
				if (reverse ? candidate > current : candidate < current) best = i;
			}
			if (best < 0) break;
			merged.Add(batches[best].Entries[consumed[best]++]);
		}

		bool hasMore = false;
		var positions = new LogEntryId[readers.Length];
		for (int i = 0; i < batches.Length; i++)
		{
			if (consumed[i] == batches[i].Entries.Count)
			{
				positions[i] = batches[i].Continuation;
				hasMore |= batches[i].HasMore;
				continue;
			}
			// Continue with the first entry not consumed (reverse positions are exclusive).
			var next = batches[i].Entries[consumed[i]].Info.Id;
			positions[i] = reverse ? new LogEntryId(next.Value + 1) : next;
			hasMore = true;
		}
		return new MultiLogBatch<T>(merged, positions, hasMore);
	}

	/// <summary>Queries all logs for entries of type <typeparamref name="T"/> and merges results by timestamp.</summary>
	public async Task<IReadOnlyList<LogEntry<T>>> QueryAsync<T>(LogQuery query = null, CancellationToken cancellationToken = default)
	{
#if NETSTANDARD2_1_OR_GREATER || NET
		// Streaming merge: with a limit, each log is only read as far as needed instead of returning up to Limit entries each.
		var merged = new List<LogEntry<T>>();
		await foreach (var entry in QueryStreamAsync<T>(query, cancellationToken).ConfigureAwait(false)) merged.Add(entry);
		return merged;
#else
		var results = new IReadOnlyList<LogEntry<T>>[readers.Length];
		for (int i = 0; i < readers.Length; i++)
		{
			results[i] = await readers[i].QueryAsync<T>(query, cancellationToken).ConfiguredAwait();
		}
		return Merge(results, query?.Reverse ?? false, query?.Limit);
#endif
	}

#if NETSTANDARD2_1_OR_GREATER || NET
	/// <summary>Streams entries of type <typeparamref name="T"/> from all logs, merged by timestamp.</summary>
	/// <remarks>Each log is enumerated lazily; only one pending entry per log is held at a time.</remarks>
	public async IAsyncEnumerable<LogEntry<T>> QueryStreamAsync<T>(LogQuery query = null, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
	{
		bool reverse = query?.Reverse ?? false;
		long remaining = query?.Limit ?? long.MaxValue;
		if (remaining <= 0) yield break;

		var enumerators = new IAsyncEnumerator<LogEntry<T>>[readers.Length];
		var hasCurrent = new bool[readers.Length];
		try
		{
			for (int i = 0; i < readers.Length; i++)
			{
				enumerators[i] = readers[i].QueryStreamAsync<T>(query, cancellationToken).GetAsyncEnumerator(cancellationToken);
				hasCurrent[i] = await enumerators[i].MoveNextAsync().ConfiguredAwait();
			}

			while (true)
			{
				// Linear selection: the number of logs is small, so a heap would not pay off.
				int best = -1;
				for (int i = 0; i < enumerators.Length; i++)
				{
					if (!hasCurrent[i]) continue;
					if (best < 0) { best = i; continue; }
					var candidate = enumerators[i].Current.Info.Timestamp;
					var current = enumerators[best].Current.Info.Timestamp;
					if (reverse ? candidate > current : candidate < current) best = i;
				}
				if (best < 0) yield break;

				yield return enumerators[best].Current;
				if (--remaining == 0) yield break;
				hasCurrent[best] = await enumerators[best].MoveNextAsync().ConfiguredAwait();
			}
		}
		finally
		{
			foreach (var enumerator in enumerators)
			{
				if (enumerator != null) await enumerator.DisposeAsync().ConfiguredAwait();
			}
		}
	}
#else
	// Per-log results are already ordered by time (index timestamps are monotonic), so a k-way merge suffices.
	private static List<LogEntry<T>> Merge<T>(IReadOnlyList<LogEntry<T>>[] results, bool reverse, int? limit)
	{
		int total = 0;
		foreach (var r in results) total += r.Count;
		if (limit.HasValue && limit.Value < total) total = Math.Max(limit.Value, 0);

		var merged = new List<LogEntry<T>>(total);
		var positions = new int[results.Length];
		while (merged.Count < total)
		{
			int best = -1;
			for (int i = 0; i < results.Length; i++)
			{
				if (positions[i] >= results[i].Count) continue;
				if (best < 0) { best = i; continue; }
				var candidate = results[i][positions[i]].Info.Timestamp;
				var current = results[best][positions[best]].Info.Timestamp;
				if (reverse ? candidate > current : candidate < current) best = i;
			}
			if (best < 0) break;
			merged.Add(results[best][positions[best]++]);
		}
		return merged;
	}
#endif
}
