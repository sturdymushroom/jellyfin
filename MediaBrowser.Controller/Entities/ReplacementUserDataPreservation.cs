using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

#pragma warning disable CS1591

namespace MediaBrowser.Controller.Entities
{
    /// <summary>
    /// Preserves per-user watched/resume state when a media file is replaced by an
    /// equivalent, higher-quality version of the same episode or movie during a
    /// library refresh. Without this, the scanner deletes the old item (its file is
    /// gone) and creates a brand-new item for the new file, discarding play state.
    /// </summary>
    public static class ReplacementUserDataPreservation
    {
        /// <summary>
        /// Determines whether <paramref name="newItem"/> is the replacement of
        /// <paramref name="removedItem"/> such that it is safe to carry user data over.
        /// Both must identify the same episode (series + season + episode number) or
        /// the same movie (overlapping provider ids, or same name and production year).
        /// </summary>
        /// <param name="removedItem">The item being removed because its file is gone.</param>
        /// <param name="newItem">A newly resolved item for the replacement file.</param>
        /// <returns><c>true</c> when the items refer to the same content and user data may be carried over.</returns>
        public static bool IsMatch(BaseItem removedItem, BaseItem newItem)
        {
            if (removedItem is null || newItem is null || removedItem.Id.Equals(newItem.Id))
            {
                return false;
            }

            // Both must describe the same content type: never carry an episode's state
            // onto a movie or vice versa, even if metadata collides.
            if (removedItem is TV.Episode oldEpisode && newItem is TV.Episode newEpisode)
            {
                return MatchesEpisode(oldEpisode, newEpisode);
            }

            if (removedItem is TV.Episode || newItem is TV.Episode)
            {
                return false;
            }

            if (removedItem is Video oldMovie && newItem is Video newMovie)
            {
                return MatchesMovie(oldMovie, newMovie);
            }

            return false;
        }

        /// <summary>
        /// Finds the replacement of <paramref name="removedItem"/> among <paramref name="newItems"/>
        /// and copies PlayCount, Played, PlaybackPositionTicks, LastPlayedDate, Likes, Favorite
        /// (and the 0-10 rating) for every user via the supplied user data manager.
        /// </summary>
        /// <param name="removedItem">The item that is about to be removed.</param>
        /// <param name="newItems">The new items resolved in this same refresh pass.</param>
        /// <param name="users">All server users.</param>
        /// <param name="userDataManager">The user data manager used to read and save user data.</param>
        /// <param name="logger">Optional logger.</param>
        /// <returns>The matched replacement item, or <c>null</c> when no replacement matched.</returns>
        public static BaseItem? PreserveUserDataAcrossReplacement(
            BaseItem removedItem,
            IReadOnlyCollection<BaseItem> newItems,
            IEnumerable<User> users,
            IUserDataManager userDataManager,
            ILogger? logger = null)
        {
            var replacement = newItems.FirstOrDefault(i => IsMatch(removedItem, i));
            if (replacement is null)
            {
                return null;
            }

            foreach (var user in users ?? Enumerable.Empty<User>())
            {
                var oldData = userDataManager.GetUserData(user, removedItem);
                if (oldData is null || IsMeaningless(oldData))
                {
                    // Nothing worth preserving for this user; don't write empty rows.
                    continue;
                }

                var carriedOver = new UserItemData
                {
                    Key = replacement.GetUserDataKeys().First(),
                    PlayCount = oldData.PlayCount,
                    Played = oldData.Played,
                    PlaybackPositionTicks = oldData.PlaybackPositionTicks,
                    LastPlayedDate = oldData.LastPlayedDate,
                    Likes = oldData.Likes,
                    IsFavorite = oldData.IsFavorite,
                    Rating = oldData.Rating
                };

                try
                {
                    userDataManager.SaveUserData(
                        user,
                        replacement,
                        carriedOver,
                        UserDataSaveReason.Import,
                        CancellationToken.None);

                    logger?.LogInformation(
                        "Carried watched/resume state from {OldName} to replacement {NewName} (user {UserName})",
                        removedItem.Name ?? removedItem.Id.ToString(),
                        replacement.Name ?? replacement.Id.ToString(),
                        user.Username);
                }
                catch (Exception ex)
                {
                    // State preservation must never fail the library scan.
                    logger?.LogError(
                        ex,
                        "Failed to carry watched/resume state from {OldId} to {NewId} for user {UserName}",
                        removedItem.Id,
                        replacement.Id,
                        user.Username);
                }
            }

            return replacement;
        }

        private static bool MatchesEpisode(TV.Episode oldEpisode, TV.Episode newEpisode)
        {
            if (oldEpisode.SeriesId.Equals(Guid.Empty) || newEpisode.SeriesId.Equals(Guid.Empty)
                || oldEpisode.SeasonId.Equals(Guid.Empty) || newEpisode.SeasonId.Equals(Guid.Empty)
                || oldEpisode.IndexNumber is not int oldNumber || newEpisode.IndexNumber is not int newNumber)
            {
                // Unresolved metadata: refuse to guess, the items may be unrelated.
                return false;
            }

            return oldEpisode.SeriesId.Equals(newEpisode.SeriesId)
                && oldEpisode.SeasonId.Equals(newEpisode.SeasonId)
                && oldNumber == newNumber;
        }

        private static bool MatchesMovie(Video oldMovie, Video newMovie)
        {
            if (HasOverlappingProviderIds(oldMovie, newMovie))
            {
                return true;
            }

            // Fallback: same name and production year without provider ids.
            if (oldMovie.ProductionYear is not int oldYear || newMovie.ProductionYear is not int newYear)
            {
                return false;
            }

            return !string.IsNullOrWhiteSpace(oldMovie.Name)
                && !string.IsNullOrWhiteSpace(newMovie.Name)
                && string.Equals(oldMovie.Name, newMovie.Name, StringComparison.OrdinalIgnoreCase)
                && oldYear == newYear;
        }

        private static bool HasOverlappingProviderIds(BaseItem oldItem, BaseItem newItem)
        {
            var oldIds = oldItem.ProviderIds;
            var newIds = newItem.ProviderIds;

            if (oldIds is null || newIds is null || oldIds.Count == 0 || newIds.Count == 0)
            {
                return false;
            }

            return oldIds.Any(kv =>
                !string.IsNullOrWhiteSpace(kv.Value)
                && newIds.TryGetValue(kv.Key, out var newValue)
                && string.Equals(kv.Value, newValue, StringComparison.OrdinalIgnoreCase));
        }

        private static bool IsMeaningless(UserItemData data)
        {
            return data.PlayCount == 0
                && !data.Played
                && data.PlaybackPositionTicks == 0
                && data.LastPlayedDate is null
                && data.Likes is null
                && !data.IsFavorite
                && data.Rating is null;
        }
    }
}
