// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System.Threading;
using System.Threading.Tasks;
using C3Presentation;
using C3UI.Localization;
using C3World;

namespace C3Runtime
{
    public sealed partial class C3Process
    {
        static partial void ComposeOnline(ref IC3Online? online) => online = new C3OnlineServices();
    }

    internal sealed class C3OnlineServices : IC3Online
    {
        public IC3MatchReports Reports { get; } = new C3OnlineMatchReports();

        public C3TakeOverRoom TakeOverRoom(C3Process process) => C3DetachedRoom.TakeOverRoom(process);

        public void Start(C3Process process)
        {
            C3HostedRoomServer.Start(process);
            C3CentralProbe.Start(process);
        }

        public Task<int?> PlayersNowAsync(C3Process process, CancellationToken cancellationToken) =>
            string.IsNullOrWhiteSpace(process.Config.Server.Coordinator) ? Task.FromResult<int?>(null)
                : C3Lobby.C3CoordinatorApi.PlayersNowAsync(C3OnlinePresence.Coordinator(process.Config.Server), cancellationToken);

        public IC3RoomConnector Play(C3Process process, C3UiText text, C3MatchRuntime match) =>
            new C3CoordinatorPlay(process, text, match);
    }
}
