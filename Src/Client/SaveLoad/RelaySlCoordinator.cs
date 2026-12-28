using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using StS2Relay.Common;

namespace StS2Relay.Client;

internal static class RelaySlCoordinator
{
    private static readonly object Sync = new();
    private static readonly TimeSpan VoteTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan BarrierTimeout = TimeSpan.FromSeconds(15);
    private static uint _nextRequestId;
    private static uint _activeRequestId;
    private static bool _hostBusy;
    private static bool _autoPending;
    private static HoldLease? _autoHold;
    private static HostVoteState? _vote;
    private static ClientSaveTransfer? _clientSave;
    private static uint _clientInitiateId;
    private static readonly Dictionary<ulong, bool> _saveReceipts = new();
    private static HashSet<ulong> _expectedReceipts = new();
    private static TaskCompletionSource<bool>? _saveReceiptWait;
    private static HostBarrierState? _hostBarrier;
    private static ClientBarrierState? _clientBarrier;

    public static bool AutoPending
    {
        get
        {
            lock (Sync)
            {
                return _autoPending;
            }
        }
    }

    public static void ResetState()
    {
        HoldLease? hold;
        HostVoteState? vote;
        TaskCompletionSource<bool>? receiptWait;
        HostBarrierState? hostBarrier;
        ClientBarrierState? clientBarrier;
        lock (Sync)
        {
            _activeRequestId = 0;
            _hostBusy = false;
            _autoPending = false;
            hold = _autoHold;
            _autoHold = null;
            vote = _vote;
            _vote = null;
            _clientSave = null;
            _clientInitiateId = 0;
            _saveReceipts.Clear();
            _expectedReceipts.Clear();
            receiptWait = _saveReceiptWait;
            _saveReceiptWait = null;
            hostBarrier = _hostBarrier;
            _hostBarrier = null;
            clientBarrier = _clientBarrier;
            _clientBarrier = null;
        }

        vote?.Completion.TrySetResult(false);
        receiptWait?.TrySetResult(false);
        hostBarrier?.Completion.TrySetResult(false);
        clientBarrier?.Completion.TrySetResult(false);
        hold?.Dispose();
    }

    public static void NotifyPeerDisconnected(ulong playerId)
    {
        lock (Sync)
        {
            if (_vote != null && _vote.Expected.Remove(playerId))
            {
                _vote.Approved.Remove(playerId);
                if (_vote.Expected.Count == 0 || _vote.Approved.Count >= _vote.Expected.Count)
                {
                    _vote.Completion.TrySetResult(true);
                }
            }

            if (_saveReceiptWait != null && _expectedReceipts.Remove(playerId))
            {
                _saveReceipts.Remove(playerId);
                if (_expectedReceipts.Count == 0 ||
                    _expectedReceipts.All(id => _saveReceipts.TryGetValue(id, out bool accepted) && accepted))
                {
                    _saveReceiptWait.TrySetResult(true);
                }
            }

            if (_hostBarrier != null && _hostBarrier.Expected.Remove(playerId))
            {
                _hostBarrier.Ready.Remove(playerId);
                if (_hostBarrier.Expected.Count == 0 || _hostBarrier.Ready.Count >= _hostBarrier.Expected.Count)
                {
                    _hostBarrier.Completion.TrySetResult(true);
                }
            }
        }
    }

    public static void RequestManualSl()
    {
        _ = RequestManualSlAsync();
    }

    public static async Task RequestManualSlAsync()
    {
        if (!ModGuard.AllowsGameplay ||
            !RelayConfig.Enabled ||
            !RunManager.Instance.IsInProgress ||
            RelaySlReloader.IsReloading ||
            ReloadGuards.IsReloading ||
            RunManager.Instance.State is { IsGameOver: true })
        {
            return;
        }

        INetGameService? service = RunManager.Instance.NetService;
        if (service == null)
        {
            return;
        }

        if (service.Type == NetGameType.Host)
        {
            uint requestId = NextRequestId();
            await ExecuteHostManualAsync(requestId, initiatorClientId: null, promptHostInCombat: true);
            return;
        }

        if (service.Type == NetGameType.Client)
        {
            uint requestId = NextRequestId();
            lock (Sync)
            {
                if (_clientInitiateId != 0 || _clientSave != null)
                {
                    RelaySlUi.ShowMessage("快速 SL", "已有 SL 请求正在处理.");
                    return;
                }

                _clientInitiateId = requestId;
            }

            service.SendMessage(new ZRelaySlInitiateMessage { ClientRequestId = requestId });
            RelayLog.Info($"已向主机发起 SL 请求, ClientRequestId={requestId}.");
            _ = ExpireClientInitiateAsync(requestId);
        }
    }

    private static async Task ExpireClientInitiateAsync(uint clientRequestId)
    {
        await Task.Delay(VoteTimeout);
        bool expired = false;
        lock (Sync)
        {
            if (_clientInitiateId == clientRequestId)
            {
                _clientInitiateId = 0;
                expired = true;
            }
        }

        if (expired)
        {
            ReconnectOverlay.Hide();
            RelaySlUi.ShowMessage("快速 SL", "等待主机响应 SL 请求超时.");
        }
    }

    public static void OnNonCombatDisconnect(ulong playerId)
    {
        if (CombatManager.Instance.IsInProgress)
        {
            return;
        }

        lock (Sync)
        {
            _autoPending = true;
        }

        _autoHold ??= SessionCoordinator.Acquire(HoldKind.TransportPaused);
        string name = RelayNameDirectory.TryGet(playerId, out string known) ? known : playerId.ToString();
        ReconnectOverlay.Show($"正在等待 {name} 重连, 接回后全队回退到房间开始.");
        RelayLog.Info($"非战斗房间玩家掉线, 等待重连后自动 SL: {name} ({playerId})");
    }

    public static void CancelAutoSlIfIdle()
    {
        if (!CombatSeatRetainer.HasRetainedPlayers)
        {
            ClearAutoHold();
        }
    }

    public static bool TryGetAutoSave(out SerializableRun? save)
    {
        save = null;
        if (!AutoPending)
        {
            return false;
        }

        save = RelaySlCheckpoint.Current;
        return save != null;
    }

    public static void BeginAutoSlAfterRejoin(ulong rejoinedPlayerId)
    {
        _ = BeginAutoSlAfterRejoinAsync(rejoinedPlayerId);
    }

    public static void RegisterHandlers(INetGameService service)
    {
        service.RegisterMessageHandler<ZRelaySlInitiateMessage>(OnInitiate);
        service.RegisterMessageHandler<ZRelaySlInitiateResponseMessage>(OnInitiateResponse);
        service.RegisterMessageHandler<ZRelaySlRequestMessage>(OnRequest);
        service.RegisterMessageHandler<ZRelaySlVoteMessage>(OnVote);
        service.RegisterMessageHandler<ZRelaySlSaveChunkMessage>(OnSaveChunk);
        service.RegisterMessageHandler<ZRelaySlSaveReceivedMessage>(OnSaveReceived);
        service.RegisterMessageHandler<ZRelaySlExecuteMessage>(OnExecute);
        service.RegisterMessageHandler<ZRelaySlBarrierReadyMessage>(OnBarrierReady);
        service.RegisterMessageHandler<ZRelaySlBarrierGoMessage>(OnBarrierGo);
        service.RegisterMessageHandler<ZRelaySlCancelMessage>(OnCancel);
    }

    public static async Task WaitBarrierAsync(
        uint requestId,
        byte stage,
        INetGameService netService,
        IReadOnlyCollection<ulong>? explicitPeers = null)
    {
        if (netService.Type == NetGameType.Host)
        {
            ulong[] remotes = (explicitPeers ?? ConnectedRemoteIds())
                .Where(id => id != netService.NetId && !CombatSeatRetainer.IsRetained(id))
                .Distinct()
                .ToArray();
            if (remotes.Length == 0)
            {
                return;
            }

            HostBarrierState barrier;
            lock (Sync)
            {
                if (_hostBarrier != null && _hostBarrier.RequestId == requestId && _hostBarrier.Stage == stage)
                {
                    barrier = _hostBarrier;
                }
                else
                {
                    barrier = new HostBarrierState(requestId, stage, remotes);
                    _hostBarrier = barrier;
                }
            }

            try
            {
                await Task.WhenAny(barrier.Completion.Task, Task.Delay(BarrierTimeout));
            }
            finally
            {
                lock (Sync)
                {
                    if (ReferenceEquals(_hostBarrier, barrier))
                    {
                        _hostBarrier = null;
                    }
                }
            }

            foreach (ulong peerId in remotes)
            {
                netService.SendMessage(new ZRelaySlBarrierGoMessage
                {
                    RequestId = requestId,
                    Stage = stage
                }, peerId);
            }

            return;
        }

        if (netService.Type == NetGameType.Client)
        {
            ClientBarrierState barrier;
            lock (Sync)
            {
                if (_clientBarrier != null && _clientBarrier.RequestId == requestId && _clientBarrier.Stage == stage)
                {
                    barrier = _clientBarrier;
                }
                else
                {
                    barrier = new ClientBarrierState(requestId, stage);
                    _clientBarrier = barrier;
                }
            }

            try
            {
                netService.SendMessage(new ZRelaySlBarrierReadyMessage
                {
                    RequestId = requestId,
                    Stage = stage
                });
                await Task.WhenAny(barrier.Completion.Task, Task.Delay(BarrierTimeout));
            }
            finally
            {
                lock (Sync)
                {
                    if (ReferenceEquals(_clientBarrier, barrier))
                    {
                        _clientBarrier = null;
                    }
                }
            }
        }
    }

    private static async Task BeginAutoSlAfterRejoinAsync(ulong rejoinedPlayerId)
    {
        _ = rejoinedPlayerId;
        if (!AutoPending || RunManager.Instance.NetService?.Type != NetGameType.Host)
        {
            return;
        }

        if (!TryAcquireHostBusy())
        {
            return;
        }

        try
        {
            SerializableRun? save = await RelaySlCheckpoint.LoadForSlAsync();
            if (save == null)
            {
                RelayLog.Warn("自动 SL 失败: 没有可用检查点.");
                ClearAutoHold();
                return;
            }

            uint requestId = NextRequestId();
            HashSet<ulong> remotes = ConnectedRemoteIds();
            ClearAutoHold();
            await SendSaveAndReloadAsync(requestId, save, remotes, automatic: true);
        }
        finally
        {
            ReleaseHostBusy();
        }
    }

    private static async Task ExecuteHostManualAsync(
        uint requestId,
        ulong? initiatorClientId,
        bool promptHostInCombat)
    {
        if (RunManager.Instance.NetService is not INetGameService host)
        {
            return;
        }

        if (!TryAcquireHostBusy())
        {
            RelaySlUi.ShowMessage("快速 SL", "已有 SL 流程正在执行.");
            return;
        }

        try
        {
            if (promptHostInCombat && CombatManager.Instance.IsInProgress)
            {
                bool proceed = await RelaySlUi.ConfirmAsync("快速 SL", "当前正在战斗中. 确定要重新载入存档吗?");
                if (!proceed)
                {
                    return;
                }
            }

            HashSet<ulong> remotes = ConnectedRemoteIds();
            ulong[] voters = remotes
                .Where(id => initiatorClientId == null || id != initiatorClientId.Value)
                .ToArray();
            if (voters.Length > 0)
            {
                HostVoteState vote = new(requestId, voters);
                lock (Sync)
                {
                    _vote = vote;
                }

                foreach (ulong playerId in voters)
                {
                    host.SendMessage(new ZRelaySlRequestMessage
                    {
                        RequestId = requestId,
                        RequiresConfirmation = true,
                        InitiatorPlayerId = initiatorClientId ?? 0,
                        Automatic = false
                    }, playerId);
                }

                ReconnectOverlay.Show("正在等待其他玩家确认 SL...");
                Task finished = await Task.WhenAny(vote.Completion.Task, Task.Delay(VoteTimeout));
                ReconnectOverlay.Hide();
                lock (Sync)
                {
                    if (ReferenceEquals(_vote, vote))
                    {
                        _vote = null;
                    }
                }

                if (finished != vote.Completion.Task || !vote.Completion.Task.Result)
                {
                    RelaySlCancelReason reason = finished != vote.Completion.Task
                        ? RelaySlCancelReason.Timeout
                        : RelaySlCancelReason.Rejected;
                    BroadcastCancel(host, remotes, requestId, reason, vote.RejectedBy);
                    RelaySlUi.ShowMessage(
                        "快速 SL",
                        reason == RelaySlCancelReason.Timeout ? "等待确认超时, 本次 SL 已取消." : "有玩家拒绝了本次 SL.");
                    return;
                }
            }

            SerializableRun? save = await RelaySlCheckpoint.LoadForSlAsync();
            if (save == null)
            {
                BroadcastCancel(host, remotes, requestId, RelaySlCancelReason.InvalidState, 0);
                RelaySlUi.ShowMessage("快速 SL", "没有找到可重新载入的存档.");
                return;
            }

            await SendSaveAndReloadAsync(requestId, save, remotes, automatic: false);
        }
        finally
        {
            ReleaseHostBusy();
        }
    }

    private static async Task SendSaveAndReloadAsync(
        uint requestId,
        SerializableRun save,
        IReadOnlyCollection<ulong> initialRemotes,
        bool automatic)
    {
        INetGameService? host = RunManager.Instance.NetService;
        if (host == null)
        {
            return;
        }

        ulong[] remotes = initialRemotes
            .Where(id => id != host.NetId && !CombatSeatRetainer.IsRetained(id))
            .Distinct()
            .ToArray();
        TaskCompletionSource<bool>? receiptWait;
        lock (Sync)
        {
            _activeRequestId = requestId;
            _saveReceipts.Clear();
            _expectedReceipts = remotes.ToHashSet();
            receiptWait = remotes.Length == 0
                ? null
                : new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _saveReceiptWait = receiptWait;
            _hostBarrier = remotes.Length == 0 ? null : new HostBarrierState(requestId, stage: 1, remotes);
        }

        byte[] bytes = SerializeSave(save);
        int chunkSize = RelayConstants.SnapshotChunkBytes;
        int total = Math.Max(1, (bytes.Length + chunkSize - 1) / chunkSize);
        foreach (ulong playerId in remotes)
        {
            host.SendMessage(new ZRelaySlRequestMessage
            {
                RequestId = requestId,
                RequiresConfirmation = false,
                InitiatorPlayerId = 0,
                Automatic = automatic
            }, playerId);

            for (int index = 0; index < total; index++)
            {
                int offset = index * chunkSize;
                int length = Math.Min(chunkSize, bytes.Length - offset);
                byte[] slice = new byte[length];
                Buffer.BlockCopy(bytes, offset, slice, 0, length);
                host.SendMessage(new ZRelaySlSaveChunkMessage
                {
                    RequestId = requestId,
                    Index = index,
                    Total = total,
                    Bytes = slice
                }, playerId);
                if ((index + 1) % 16 == 0)
                {
                    await Task.Yield();
                }
            }
        }

        if (receiptWait != null)
        {
            Task finished = await Task.WhenAny(receiptWait.Task, Task.Delay(VoteTimeout));
            lock (Sync)
            {
                if (ReferenceEquals(_saveReceiptWait, receiptWait))
                {
                    _saveReceiptWait = null;
                }
            }

            if (finished != receiptWait.Task || !receiptWait.Task.Result)
            {
                RelaySlCancelReason reason = finished != receiptWait.Task
                    ? RelaySlCancelReason.Timeout
                    : RelaySlCancelReason.InvalidState;
                BroadcastCancel(host, remotes, requestId, reason, 0);
                RelaySlUi.ShowMessage(
                    "快速 SL",
                    reason == RelaySlCancelReason.Timeout ? "等待客机接收存档超时." : "客机校验 SL 存档失败, 已取消重载.");
                return;
            }
        }

        ulong[] activePeers = ConnectedRemoteIds()
            .Where(remotes.Contains)
            .ToArray();
        lock (Sync)
        {
            _hostBarrier = activePeers.Length == 0 ? null : new HostBarrierState(requestId, stage: 1, activePeers);
        }

        foreach (ulong playerId in activePeers)
        {
            host.SendMessage(
                new ZRelaySlExecuteMessage
                {
                    RequestId = requestId,
                    RoomIndex = RunManager.Instance.State?.CurrentRoom?.Id ?? -1,
                    NextRoomId = RunManager.Instance.State?.NextRoomId ?? -1
                },
                playerId);
        }

        await RelaySlReloader.ReloadAsync(save, requestId, activePeers);
    }

    private static void BroadcastCancel(
        INetGameService host,
        IEnumerable<ulong> targets,
        uint requestId,
        RelaySlCancelReason reason,
        ulong relatedPlayerId)
    {
        foreach (ulong playerId in targets)
        {
            host.SendMessage(new ZRelaySlCancelMessage
            {
                RequestId = requestId,
                Reason = reason,
                RelatedPlayerId = relatedPlayerId
            }, playerId);
        }
    }

    private static void OnInitiate(ZRelaySlInitiateMessage message, ulong senderId)
    {
        if (RunManager.Instance.NetService?.Type != NetGameType.Host)
        {
            return;
        }

        _ = HandleClientInitiateAsync(message, senderId);
    }

    private static async Task HandleClientInitiateAsync(ZRelaySlInitiateMessage message, ulong senderId)
    {
        if (RunManager.Instance.NetService is not INetGameService host)
        {
            return;
        }

        lock (Sync)
        {
            if (_hostBusy || RelaySlReloader.IsReloading || ReloadGuards.IsReloading)
            {
                host.SendMessage(new ZRelaySlInitiateResponseMessage
                {
                    ClientRequestId = message.ClientRequestId,
                    HostRequestId = 0,
                    Approved = false,
                    Reason = RelaySlCancelReason.InvalidState,
                    WaitingForOtherPlayers = false
                }, senderId);
                return;
            }
        }

        string senderName = RelayNameDirectory.TryGet(senderId, out string known) ? known : $"玩家 {senderId}";
        bool approved = await RelaySlUi.ConfirmAsync("快速 SL", $"{senderName} 请求重新载入当前存档, 是否同意?");
        uint hostRequestId = approved ? NextRequestId() : 0;
        HashSet<ulong> remotes = ConnectedRemoteIds();
        bool waitingOthers = approved && remotes.Any(id => id != senderId);
        host.SendMessage(new ZRelaySlInitiateResponseMessage
        {
            ClientRequestId = message.ClientRequestId,
            HostRequestId = hostRequestId,
            Approved = approved,
            Reason = approved ? RelaySlCancelReason.InvalidState : RelaySlCancelReason.Rejected,
            WaitingForOtherPlayers = waitingOthers
        }, senderId);

        if (approved)
        {
            await ExecuteHostManualAsync(hostRequestId, initiatorClientId: senderId, promptHostInCombat: false);
        }
    }

    private static void OnInitiateResponse(ZRelaySlInitiateResponseMessage message, ulong _)
    {
        lock (Sync)
        {
            if (_clientInitiateId != message.ClientRequestId)
            {
                return;
            }

            _clientInitiateId = 0;
            if (message.Approved && message.HostRequestId != 0)
            {
                _clientSave = new ClientSaveTransfer(message.HostRequestId);
            }
        }

        if (!message.Approved)
        {
            RelaySlUi.ShowMessage(
                "快速 SL",
                message.Reason == RelaySlCancelReason.InvalidState ? "当前状态暂无法发起 SL." : "主机拒绝了本次 SL 请求.");
            return;
        }

        if (message.WaitingForOtherPlayers)
        {
            ReconnectOverlay.Show("主机已同意, 正在等待其他玩家确认...");
        }
    }

    private static void OnRequest(ZRelaySlRequestMessage message, ulong senderId)
    {
        if (RunManager.Instance.NetService?.Type != NetGameType.Client)
        {
            return;
        }

        _ = HandleHostRequestAsync(message);
        _ = senderId;
    }

    private static async Task HandleHostRequestAsync(ZRelaySlRequestMessage message)
    {
        if (!message.RequiresConfirmation)
        {
            lock (Sync)
            {
                if (_clientSave == null || _clientSave.RequestId != message.RequestId)
                {
                    _clientSave = new ClientSaveTransfer(message.RequestId);
                }
            }

            return;
        }

        bool approved = true;
        if (!message.Automatic)
        {
            string body = message.InitiatorPlayerId == 0
                ? "主机请求重新载入当前存档, 是否同意?"
                : "有玩家请求重新载入当前存档, 是否同意?";
            Task<bool> answer = RelaySlUi.ConfirmAsync("快速 SL", body);
            Task finished = await Task.WhenAny(answer, Task.Delay(VoteTimeout));
            if (finished != answer)
            {
                RelaySlUi.DismissConfirm(false);
                approved = false;
                RelayLog.Warn("SL 确认超时, 已关闭请求框.");
            }
            else
            {
                approved = await answer;
            }
        }

        if (approved)
        {
            lock (Sync)
            {
                _clientSave = new ClientSaveTransfer(message.RequestId);
            }
        }

        RunManager.Instance.NetService?.SendMessage(new ZRelaySlVoteMessage
        {
            RequestId = message.RequestId,
            Approved = approved
        });

        if (!approved)
        {
            RelayLog.Warn("已拒绝主机的 SL 请求.");
        }
    }

    private static void OnVote(ZRelaySlVoteMessage message, ulong senderId)
    {
        HostVoteState? vote;
        lock (Sync)
        {
            vote = _vote;
            if (vote == null || vote.RequestId != message.RequestId || !vote.Expected.Contains(senderId))
            {
                return;
            }

            if (!message.Approved)
            {
                vote.RejectedBy = senderId;
                vote.Completion.TrySetResult(false);
                return;
            }

            vote.Approved.Add(senderId);
            if (vote.Approved.Count >= vote.Expected.Count)
            {
                vote.Completion.TrySetResult(true);
            }
        }
    }

    private static void OnSaveChunk(ZRelaySlSaveChunkMessage message, ulong _)
    {
        ClientSaveTransfer? transfer;
        bool shouldAssemble = false;
        lock (Sync)
        {
            transfer = _clientSave;
            if (transfer == null ||
                transfer.RequestId != message.RequestId ||
                message.Total <= 0 ||
                message.Total > 4096 ||
                message.Index < 0 ||
                message.Index >= message.Total ||
                transfer.Assembled)
            {
                return;
            }

            transfer.AcceptChunk(message);
            if (transfer.IsComplete)
            {
                transfer.Assembled = true;
                shouldAssemble = true;
            }
        }

        if (!shouldAssemble || transfer == null)
        {
            return;
        }

        bool accepted = transfer.TryAssemble(out SerializableRun? save) && save != null;
        lock (Sync)
        {
            transfer.Save = save;
        }

        RunManager.Instance.NetService?.SendMessage(new ZRelaySlSaveReceivedMessage
        {
            RequestId = message.RequestId,
            Accepted = accepted
        });
    }

    private static void OnSaveReceived(ZRelaySlSaveReceivedMessage message, ulong senderId)
    {
        lock (Sync)
        {
            if (_activeRequestId != message.RequestId || !_expectedReceipts.Contains(senderId))
            {
                return;
            }

            _saveReceipts[senderId] = message.Accepted;
            if (!message.Accepted)
            {
                _saveReceiptWait?.TrySetResult(false);
                return;
            }

            if (_expectedReceipts.Count > 0 &&
                _expectedReceipts.All(id => _saveReceipts.TryGetValue(id, out bool accepted) && accepted))
            {
                _saveReceiptWait?.TrySetResult(true);
            }
        }
    }

    private static void OnExecute(ZRelaySlExecuteMessage message, ulong senderId)
    {
        _ = senderId;
        SerializableRun? save;
        lock (Sync)
        {
            if (_clientSave?.Save == null || _clientSave.RequestId != message.RequestId)
            {
                save = null;
            }
            else
            {
                save = _clientSave.Save;
                _clientSave = null;
                _clientBarrier = new ClientBarrierState(message.RequestId, stage: 1);
            }
        }

        if (save == null)
        {
            RelayLog.Warn($"收到 SL 执行消息, 但本地还没有就绪存档, RequestId={message.RequestId}.");
            return;
        }

        if (message.RoomIndex >= 0)
        {
            RoomLocationAlign.RememberHostLocation(message.RoomIndex, message.NextRoomId);
        }

        RelaySlUi.DismissConfirm(false);
        ReconnectOverlay.Hide();
        _ = ReloadWithoutWaitAsync(save, message.RequestId);
    }

    private static async Task ReloadWithoutWaitAsync(SerializableRun save, uint requestId)
    {
        await RelaySlReloader.ReloadAsync(save, requestId);
    }

    private static void OnBarrierReady(ZRelaySlBarrierReadyMessage message, ulong senderId)
    {
        if (RunManager.Instance.NetService?.Type != NetGameType.Host)
        {
            return;
        }

        lock (Sync)
        {
            if (_hostBarrier == null)
            {
                _hostBarrier = new HostBarrierState(message.RequestId, message.Stage, ConnectedRemoteIds());
            }

            if (_hostBarrier.RequestId != message.RequestId ||
                _hostBarrier.Stage != message.Stage ||
                !_hostBarrier.Expected.Contains(senderId))
            {
                return;
            }

            _hostBarrier.Ready.Add(senderId);
            if (_hostBarrier.Ready.Count >= _hostBarrier.Expected.Count)
            {
                _hostBarrier.Completion.TrySetResult(true);
            }
        }
    }

    private static void OnBarrierGo(ZRelaySlBarrierGoMessage message, ulong _)
    {
        if (RunManager.Instance.NetService?.Type != NetGameType.Client)
        {
            return;
        }

        lock (Sync)
        {
            if (_clientBarrier == null ||
                _clientBarrier.RequestId != message.RequestId ||
                _clientBarrier.Stage != message.Stage)
            {
                _clientBarrier = new ClientBarrierState(message.RequestId, message.Stage);
            }

            _clientBarrier.Completion.TrySetResult(true);
        }
    }

    private static void OnCancel(ZRelaySlCancelMessage message, ulong _)
    {
        bool matched = false;
        lock (Sync)
        {
            if (_clientSave != null && (message.RequestId == 0 || _clientSave.RequestId == message.RequestId))
            {
                _clientSave = null;
                matched = true;
            }

            if (_clientInitiateId != 0)
            {
                _clientInitiateId = 0;
                matched = true;
            }

            if (_clientBarrier != null && _clientBarrier.RequestId == message.RequestId)
            {
                _clientBarrier.Completion.TrySetResult(false);
                _clientBarrier = null;
            }
        }

        RelaySlUi.DismissConfirm(false);
        ReconnectOverlay.Hide();
        if (!matched)
        {
            return;
        }

        RelaySlUi.ShowMessage("快速 SL", message.Reason == RelaySlCancelReason.Timeout ? "本次 SL 已超时取消." : "本次 SL 已取消.");
    }

    private static bool TryAcquireHostBusy()
    {
        lock (Sync)
        {
            if (_hostBusy || RelaySlReloader.IsReloading || ReloadGuards.IsReloading)
            {
                return false;
            }

            _hostBusy = true;
            return true;
        }
    }

    private static void ReleaseHostBusy()
    {
        lock (Sync)
        {
            _hostBusy = false;
        }
    }

    private static void ClearAutoHold()
    {
        HoldLease? hold;
        lock (Sync)
        {
            _autoPending = false;
            hold = _autoHold;
            _autoHold = null;
        }

        hold?.Dispose();
        ReconnectOverlay.Hide();
    }

    private static HashSet<ulong> ConnectedRemoteIds()
    {
        HashSet<ulong> ids = new();
        INetGameService? service = RunManager.Instance.NetService;
        if (service == null)
        {
            return ids;
        }

        foreach (ulong playerId in RunManager.Instance.RunLobby?.PlayerIds ?? Array.Empty<ulong>())
        {
            if (playerId != service.NetId && !CombatSeatRetainer.IsRetained(playerId))
            {
                ids.Add(playerId);
            }
        }

        return ids;
    }

    private static uint NextRequestId()
    {
        lock (Sync)
        {
            _nextRequestId++;
            if (_nextRequestId == 0)
            {
                _nextRequestId++;
            }

            return _nextRequestId;
        }
    }

    private static byte[] SerializeSave(SerializableRun save)
    {
        PacketWriter writer = new();
        writer.Write(save);
        return writer.Buffer.AsSpan(0, writer.BytePosition).ToArray();
    }

    private sealed class HostVoteState
    {
        public HostVoteState(uint requestId, IEnumerable<ulong> expected)
        {
            RequestId = requestId;
            Expected = expected.ToHashSet();
        }

        public uint RequestId { get; }
        public HashSet<ulong> Expected { get; }
        public HashSet<ulong> Approved { get; } = new();
        public ulong RejectedBy { get; set; }
        public TaskCompletionSource<bool> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class HostBarrierState
    {
        public HostBarrierState(uint requestId, byte stage, IEnumerable<ulong> expected)
        {
            RequestId = requestId;
            Stage = stage;
            Expected = expected.ToHashSet();
            if (Expected.Count == 0)
            {
                Completion.TrySetResult(true);
            }
        }

        public uint RequestId { get; }
        public byte Stage { get; }
        public HashSet<ulong> Expected { get; }
        public HashSet<ulong> Ready { get; } = new();
        public TaskCompletionSource<bool> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class ClientBarrierState
    {
        public ClientBarrierState(uint requestId, byte stage)
        {
            RequestId = requestId;
            Stage = stage;
        }

        public uint RequestId { get; }
        public byte Stage { get; }
        public TaskCompletionSource<bool> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class ClientSaveTransfer
    {
        private readonly Dictionary<int, byte[]> _parts = new();

        public ClientSaveTransfer(uint requestId) => RequestId = requestId;

        public uint RequestId { get; }
        public int Total { get; private set; }
        public bool Assembled { get; set; }
        public SerializableRun? Save { get; set; }
        public bool IsComplete => Total > 0 && _parts.Count == Total;

        public void AcceptChunk(ZRelaySlSaveChunkMessage message)
        {
            if (Total == 0)
            {
                Total = message.Total;
            }
            else if (Total != message.Total)
            {
                return;
            }

            _parts[message.Index] = message.Bytes;
        }

        public bool TryAssemble(out SerializableRun? save)
        {
            save = null;
            try
            {
                long length = 0;
                for (int index = 0; index < Total; index++)
                {
                    if (!_parts.TryGetValue(index, out byte[]? part))
                    {
                        return false;
                    }

                    length += part.Length;
                    if (length > RelayConstants.MaxFramePayloadBytes * 4L)
                    {
                        return false;
                    }
                }

                byte[] assembled = new byte[(int)length];
                int offset = 0;
                for (int index = 0; index < Total; index++)
                {
                    byte[] part = _parts[index];
                    Buffer.BlockCopy(part, 0, assembled, offset, part.Length);
                    offset += part.Length;
                }

                PacketReader reader = new();
                reader.Reset(assembled);
                save = reader.Read<SerializableRun>();
                return true;
            }
            catch (Exception error)
            {
                RelayLog.Warn($"解析 SL 存档失败: {error.Message}");
                return false;
            }
        }
    }
}
