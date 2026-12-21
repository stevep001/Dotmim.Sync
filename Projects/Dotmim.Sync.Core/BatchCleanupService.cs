using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Dotmim.Sync
{
    /// <summary>
    /// Default implementation of IBatchCleanupService for cleaning up orphaned batch directories.
    /// </summary>
    public class BatchCleanupService : IBatchCleanupService
    {
        /// <summary>
        /// UTC timestamp format that every batch directory name starts with.
        /// </summary>
        public const string TimestampFormat = "yyyyMMddHHmm";

        /// <inheritdoc />
        public Task<int> CleanupExpiredBatchesAsync(SyncOptions options, CancellationToken cancellationToken = default)
            => this.CleanupExpiredBatchesAsync(options, options.BatchRetentionPeriod, cancellationToken);

        /// <inheritdoc />
        public Task<int> CleanupExpiredBatchesAsync(SyncOptions options, TimeSpan retentionPeriod, CancellationToken cancellationToken = default)
        {
            // Called at every session start: a misconfigured BatchDirectory must not fail the sync.
            if (string.IsNullOrEmpty(options.BatchDirectory))
                return Task.FromResult(0);

            return this.CleanupAsync(options.BatchDirectory, retentionPeriod, options.Logger, cancellationToken);
        }

        /// <inheritdoc/>
        public Task<int> CleanupExpiredBatchesAsync(string batchDirectory, TimeSpan retentionPeriod, CancellationToken cancellationToken = default)
            => this.CleanupAsync(batchDirectory, retentionPeriod, null, cancellationToken);

        /// <inheritdoc />
        public Task<IList<string>> GetExpiredBatchDirectoriesAsync(SyncOptions options, TimeSpan retentionPeriod, CancellationToken cancellationToken = default)
            => this.GetExpiredBatchDirectoriesAsync(options.BatchDirectory, retentionPeriod, cancellationToken);

        /// <inheritdoc/>
        public async Task<IList<string>> GetExpiredBatchDirectoriesAsync(string batchDirectory, TimeSpan retentionPeriod, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrEmpty(batchDirectory))
                throw new ArgumentException("Batch directory cannot be null or empty.", nameof(batchDirectory));

            if (!Directory.Exists(batchDirectory) || retentionPeriod <= TimeSpan.Zero)
                return new List<string>();

            var cutoffTimestamp = (DateTime.UtcNow - retentionPeriod).ToString(TimestampFormat, CultureInfo.InvariantCulture);

            return await Task.Run(
                () =>
                {
                    try
                    {
                        return (IList<string>)Directory.EnumerateDirectories(batchDirectory)
                            .Where(dir => IsExpired(Path.GetFileName(dir), cutoffTimestamp))
                            .OrderBy(Path.GetFileName)
                            .ToList();
                    }
                    catch (IOException)
                    {
                        return new List<string>();
                    }
                    catch (UnauthorizedAccessException)
                    {
                        return new List<string>();
                    }
                }, cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Whether a directory name carries a timestamp prefix at or before the cutoff. Names without the prefix are never expired.
        /// </summary>
        internal static bool IsExpired(string directoryName, string cutoffTimestamp)
        {
            var length = TimestampFormat.Length;

            return directoryName != null
                && directoryName.Length >= length
                && directoryName.Take(length).All(char.IsDigit)
                && string.CompareOrdinal(directoryName.Substring(0, length), cutoffTimestamp) <= 0;
        }

        private async Task<int> CleanupAsync(string batchDirectory, TimeSpan retentionPeriod, ILogger logger, CancellationToken cancellationToken)
        {
            // Checked before the directory so a disabled cleanup never throws on a missing BatchDirectory.
            if (retentionPeriod <= TimeSpan.Zero)
                return 0;

            var expiredDirectories = await this.GetExpiredBatchDirectoriesAsync(batchDirectory, retentionPeriod, cancellationToken).ConfigureAwait(false);

            int cleanedCount = 0;

            foreach (var directory in expiredDirectories)
            {
                cancellationToken.ThrowIfCancellationRequested();

                // One undeletable directory (locked file, concurrent session already removed it) must not fail the sync.
                try
                {
                    if (Directory.Exists(directory))
                    {
                        Directory.Delete(directory, recursive: true);
                        cleanedCount++;
                    }
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    logger?.LogWarning(ex, "Could not delete expired batch directory {Directory}", directory);
                }
            }

            return cleanedCount;
        }
    }
}
