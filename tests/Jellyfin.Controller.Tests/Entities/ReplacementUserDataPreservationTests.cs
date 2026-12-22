using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.LiveTv;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using Moq;
using Xunit;

namespace Jellyfin.Controller.Tests.Entities
{
    /// <summary>
    /// Tests for watched/resume state preservation when media files are replaced
    /// during a library refresh.
    /// </summary>
    public sealed class ReplacementUserDataPreservationTests : IAsyncLifetime
    {
        private ILibraryManager? _previousLibraryManager;
        private IRecordingsManager? _previousRecordingsManager;

        // Episode/Video key lookups poke several static services; substitute
        // benign mocks so the static lookups are safe and return null/defaults.
        public ValueTask InitializeAsync()
        {
            _previousLibraryManager = BaseItem.LibraryManager;
            _previousRecordingsManager = Video.RecordingsManager;
            BaseItem.LibraryManager = new Mock<ILibraryManager>().Object;
            var recordingsManager = new Mock<IRecordingsManager>();
            recordingsManager.Setup(r => r.GetActiveRecordingInfo(It.IsAny<string>())).Returns((ActiveRecordingInfo?)null);
            Video.RecordingsManager = recordingsManager.Object;
            return ValueTask.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            BaseItem.LibraryManager = _previousLibraryManager;
            Video.RecordingsManager = _previousRecordingsManager;
            return ValueTask.CompletedTask;
        }

        [Fact]
        public void IsMatch_EpisodesInSameSeriesSeasonAndNumber_Matches()
        {
            var seriesId = Guid.NewGuid();
            var seasonId = Guid.NewGuid();

            var oldItem = new Episode
            {
                Id = Guid.NewGuid(),
                SeriesId = seriesId,
                SeasonId = seasonId,
                IndexNumber = 5
            };
            var newItem = new Episode
            {
                Id = Guid.NewGuid(),
                SeriesId = seriesId,
                SeasonId = seasonId,
                IndexNumber = 5
            };

            Assert.True(ReplacementUserDataPreservation.IsMatch(oldItem, newItem));
        }

        [Fact]
        public void IsMatch_EpisodesDifferentEpisodeNumber_DoesNotMatch()
        {
            var seriesId = Guid.NewGuid();
            var seasonId = Guid.NewGuid();

            var oldItem = new Episode
            {
                Id = Guid.NewGuid(),
                SeriesId = seriesId,
                SeasonId = seasonId,
                IndexNumber = 5
            };
            var newItem = new Episode
            {
                Id = Guid.NewGuid(),
                SeriesId = seriesId,
                SeasonId = seasonId,
                IndexNumber = 6
            };

            Assert.False(ReplacementUserDataPreservation.IsMatch(oldItem, newItem));
        }

        [Fact]
        public void IsMatch_EpisodesDifferentSeason_DoesNotMatch()
        {
            var seriesId = Guid.NewGuid();

            var oldItem = new Episode
            {
                Id = Guid.NewGuid(),
                SeriesId = seriesId,
                SeasonId = Guid.NewGuid(),
                IndexNumber = 5
            };
            var newItem = new Episode
            {
                Id = Guid.NewGuid(),
                SeriesId = seriesId,
                SeasonId = Guid.NewGuid(),
                IndexNumber = 5
            };

            Assert.False(ReplacementUserDataPreservation.IsMatch(oldItem, newItem));
        }

        [Fact]
        public void IsMatch_EpisodeWithUnresolvedIds_DoesNotMatch()
        {
            var oldItem = new Episode
            {
                Id = Guid.NewGuid(),
                SeriesId = Guid.NewGuid(),
                SeasonId = Guid.Empty, // metadata not yet resolved
                IndexNumber = 5
            };
            var newItem = new Episode
            {
                Id = Guid.NewGuid(),
                SeriesId = Guid.NewGuid(), // different series, but old ids are ambiguous
                SeasonId = Guid.NewGuid(),
                IndexNumber = 5
            };

            Assert.False(ReplacementUserDataPreservation.IsMatch(oldItem, newItem));
        }

        [Fact]
        public void IsMatch_MoviesWithOverlappingProviderIds_Matches()
        {
            var oldItem = new Movie
            {
                Id = Guid.NewGuid(),
                Name = "Some Movie",
                ProductionYear = 2010,
                ProviderIds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["Tmdb"] = "12345"
                }
            };
            var newItem = new Movie
            {
                Id = Guid.NewGuid(),
                Name = "Some Movie (2010) upgraded",
                ProductionYear = 2011,
                ProviderIds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["Tmdb"] = "12345",
                    ["Imdb"] = "tt0001"
                }
            };

            Assert.True(ReplacementUserDataPreservation.IsMatch(oldItem, newItem));
        }

        [Fact]
        public void IsMatch_MoviesWithDifferingProviderIdsAndYear_DoesNotMatch()
        {
            var oldItem = new Movie
            {
                Id = Guid.NewGuid(),
                Name = "Remake of a Movie",
                ProductionYear = 1998,
                ProviderIds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["Tmdb"] = "aaaa"
                }
            };
            var newItem = new Movie
            {
                Id = Guid.NewGuid(),
                Name = "Remake of a Movie",
                ProductionYear = 2013,
                ProviderIds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["Tmdb"] = "bbbb"
                }
            };

            Assert.False(ReplacementUserDataPreservation.IsMatch(oldItem, newItem));
        }

        [Fact]
        public void IsMatch_MoviesWithMatchingNameAndYearWithoutProviderIds_Matches()
        {
            var oldItem = new Movie
            {
                Id = Guid.NewGuid(),
                Name = "Classic Movie",
                ProductionYear = 1998,
                ProviderIds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            };
            var newItem = new Movie
            {
                Id = Guid.NewGuid(),
                Name = "classic movie",
                ProductionYear = 1998,
                ProviderIds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            };

            Assert.True(ReplacementUserDataPreservation.IsMatch(oldItem, newItem));
        }

        [Fact]
        public void IsMatch_EpisodeOntoMovie_DoesNotMatch()
        {
            var oldItem = new Episode
            {
                Id = Guid.NewGuid(),
                SeriesId = Guid.NewGuid(),
                SeasonId = Guid.NewGuid(),
                IndexNumber = 5
            };
            var newItem = new Movie
            {
                Id = Guid.NewGuid(),
                Name = "An unrelated movie",
                ProductionYear = 2020
            };

            Assert.False(ReplacementUserDataPreservation.IsMatch(oldItem, newItem));
        }

        [Fact]
        public void IsMatch_SameItem_DoesNotMatch()
        {
            var id = Guid.NewGuid();
            var oldItem = new Movie
            {
                Id = id,
                Name = "Same Movie",
                ProductionYear = 2000
            };
            var newItem = new Movie
            {
                Id = id,
                Name = "Same Movie",
                ProductionYear = 2000
            };

            Assert.False(ReplacementUserDataPreservation.IsMatch(oldItem, newItem));
        }

        [Fact]
        public void CaptureAndApplyUserData_CopiesWatchedAndResumeState()
        {
            var seriesId = Guid.NewGuid();
            var seasonId = Guid.NewGuid();
            var oldItem = new Episode
            {
                Id = Guid.NewGuid(),
                SeriesId = seriesId,
                SeasonId = seasonId,
                IndexNumber = 2
            };
            var newItem = new Episode
            {
                Id = Guid.NewGuid(),
                SeriesId = seriesId,
                SeasonId = seasonId,
                IndexNumber = 2
            };

            var userA = new User("userA", "Default", "Default") { Id = Guid.NewGuid() };
            var userB = new User("userB", "Default", "Default") { Id = Guid.NewGuid() };

            var userDataManager = new FakeUserDataManager();
            userDataManager.Store(userA, oldItem, new UserItemData
            {
                Key = oldItem.GetUserDataKeys()[0],
                PlayCount = 3,
                Played = true,
                PlaybackPositionTicks = 123_000_000,
                LastPlayedDate = new DateTime(2026, 11, 1, 12, 0, 0, DateTimeKind.Utc),
                Likes = true,
                IsFavorite = true,
                Rating = 8.5
            });

            var snapshots = ReplacementUserDataPreservation.CaptureUserDataForReplacement(
                oldItem,
                [newItem],
                [userA, userB],
                userDataManager);

            Assert.Single(snapshots);
            var replacement = snapshots[0].Replacement;
            Assert.Same(newItem, replacement);

            ReplacementUserDataPreservation.ApplyCapturedUserData(snapshots, userDataManager);

            var carried = userDataManager.Retrieve(userA, newItem);
            Assert.NotNull(carried);
            Assert.Equal(3, carried!.PlayCount);
            Assert.True(carried.Played);
            Assert.Equal(123_000_000, carried.PlaybackPositionTicks);
            Assert.Equal(new DateTime(2026, 11, 1, 12, 0, 0, DateTimeKind.Utc), carried.LastPlayedDate);
            Assert.True(carried.Likes);
            Assert.True(carried.IsFavorite);
            Assert.Equal(8.5, carried.Rating);
            Assert.Equal(newItem.GetUserDataKeys()[0], carried.Key);

            // userB had no state on the old item: nothing written for them.
            Assert.Null(userDataManager.Retrieve(userB, newItem));

            // The old item's data is untouched.
            var oldData = userDataManager.Retrieve(userA, oldItem);
            Assert.NotNull(oldData);
            Assert.Equal(3, oldData!.PlayCount);
        }

        [Fact]
        public void CaptureAndApplyUserData_DoesNotWriteEmptyStateForExistingData()
        {
            var seriesId = Guid.NewGuid();
            var seasonId = Guid.NewGuid();
            var oldItem = new Episode
            {
                Id = Guid.NewGuid(),
                SeriesId = seriesId,
                SeasonId = seasonId,
                IndexNumber = 2
            };
            var newItem = new Episode
            {
                Id = Guid.NewGuid(),
                SeriesId = seriesId,
                SeasonId = seasonId,
                IndexNumber = 2
            };

            var user = new User("userC", "Default", "Default") { Id = Guid.NewGuid() };
            var userDataManager = new FakeUserDataManager();
            userDataManager.Store(user, oldItem, new UserItemData
            {
                Key = oldItem.GetUserDataKeys()[0],
                PlaybackPositionTicks = 42 // non-zero position is meaningful and must carry over
            });

            var snapshots = ReplacementUserDataPreservation.CaptureUserDataForReplacement(
                oldItem,
                [newItem],
                [user],
                userDataManager);
            ReplacementUserDataPreservation.ApplyCapturedUserData(snapshots, userDataManager);

            var carried = userDataManager.Retrieve(user, newItem);
            Assert.NotNull(carried);
            Assert.Equal(42, carried!.PlaybackPositionTicks);
            Assert.False(carried.Played);
        }

        [Fact]
        public void CaptureUserData_NoMatchingReplacement_ReturnsEmpty()
        {
            var oldItem = new Episode
            {
                Id = Guid.NewGuid(),
                SeriesId = Guid.NewGuid(),
                SeasonId = Guid.NewGuid(),
                IndexNumber = 2
            };
            var unrelated = new Movie
            {
                Id = Guid.NewGuid(),
                Name = "Unrelated Movie",
                ProductionYear = 2015
            };

            var user = new User("userD", "Default", "Default") { Id = Guid.NewGuid() };
            var userDataManager = new FakeUserDataManager();
            userDataManager.Store(user, oldItem, new UserItemData
            {
                Key = oldItem.GetUserDataKeys()[0],
                Played = true
            });

            var snapshots = ReplacementUserDataPreservation.CaptureUserDataForReplacement(
                oldItem,
                [unrelated],
                [user],
                userDataManager);

            Assert.Empty(snapshots);
            Assert.Null(userDataManager.Retrieve(user, unrelated));
        }

        private sealed class FakeUserDataManager : IUserDataManager
        {
            private readonly Dictionary<(Guid UserId, string Key), UserItemData> _store = new();

#pragma warning disable CS0067
            public event EventHandler<UserDataSaveEventArgs>? UserDataSaved;
#pragma warning restore CS0067

            /// <summary>
            /// Gets a value indicating whether SaveUserData was called.
            /// </summary>
            public bool SavedCalled { get; private set; }

            public void Store(User user, BaseItem item, UserItemData data)
            {
                _store[(user.Id, item.GetUserDataKeys()[0])] = data;
            }

            public UserItemData? Retrieve(User user, BaseItem item)
            {
                return _store.TryGetValue((user.Id, item.GetUserDataKeys()[0]), out var data) ? data : null;
            }

            public void SaveUserData(User user, BaseItem item, UserItemData userData, UserDataSaveReason reason, CancellationToken cancellationToken)
            {
                _store[(user.Id, item.GetUserDataKeys()[0])] = userData;
                SavedCalled = true;
            }

            public void SaveUserData(User user, BaseItem item, UpdateUserItemDataDto userDataDto, UserDataSaveReason reason)
            {
                throw new NotImplementedException();
            }

            public UserItemData? GetUserData(User user, BaseItem item) => Retrieve(user, item);

            public UserItemDataDto? GetUserDataDto(BaseItem item, User user) => throw new NotImplementedException();

            public Dictionary<Guid, UserItemData> GetUserDataBatch(IReadOnlyList<BaseItem> items, User user)
                => throw new NotImplementedException();

            public VersionResumeData? GetResumeUserData(User user, BaseItem item) => throw new NotImplementedException();

            public IReadOnlyDictionary<Guid, VersionResumeData> GetResumeUserDataBatch(IReadOnlyList<BaseItem> items, User user)
                => throw new NotImplementedException();

            public UserItemDataDto? GetUserDataDto(BaseItem item, BaseItemDto? itemDto, User user, DtoOptions options)
                => throw new NotImplementedException();

            public bool UpdatePlayState(BaseItem item, UserItemData data, long? reportedPositionTicks)
                => throw new NotImplementedException();

            public void ResetPlaybackStreamSelections(User user, BaseItem item)
                => throw new NotImplementedException();
        }
    }
}
