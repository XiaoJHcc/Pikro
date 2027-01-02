using System.Collections.Immutable;
using PhotoViewer.Core.Design;
using PhotoViewer.Core.Exif;
using PhotoViewer.Core.Library;
using PhotoViewer.Core.Platform;
using PhotoViewer.Core.Rating.Sync;
using PhotoViewer.Core.Settings;
using PhotoViewer.Core.Storage;
using PhotoViewer.Core.Storage.IO;

namespace PhotoViewer.Core.Rating;

public enum RatingWriteOutcome
{
    /// <summary>组内全部文件目标已写入并通过写后校验；<see cref="Applied"/> 与 <see cref="NoChange"/> 均允许上层同步数据库。</summary>
    Applied,

    /// <summary>组内全部来源本来就已经是目标值，没有发生任何物理修改。</summary>
    NoChange,

    /// <summary>等待期间被同组更新的请求取代，未做任何物理修改。</summary>
    Superseded,

    /// <summary>写入中途失败，已按逆序补偿，全部已写来源均证实恢复到写入前状态且期间来源集合未外部变化。</summary>
    RolledBack,

    /// <summary>写入失败且存在未证实恢复、来源集合期间外部变化或安全模式关闭下已写来源保留；组内可能不一致，需按逐来源状态重新展示。</summary>
    Partial,

    /// <summary>首次物理修改前被取消，未做任何物理修改。</summary>
    Canceled,
}

/// <summary>
/// 一次评分事务在组锁内冻结的不可变策略快照：本次文件事务与 <c>library.db</c> 同步全程共享同一份配置。
/// </summary>
public sealed record RatingWritePolicySnapshot(
    ImmutableArray<RatingSourceSetting> RatingSources,
    bool AutoCreateXmpSidecar,
    bool SafeSetRating,
    bool DatabaseEnabled,
    bool AllowAutoCreateSidecar = true)
{
    public bool IsRatingSourceEnabled(string id) =>
        RatingPolicySources.IsEnabled(RatingSources, id);

    public bool IsAutoCreateXmpEffective =>
        AutoCreateXmpSidecar && IsRatingSourceEnabled(RatingSourceIds.Sidecar);
}

/// <summary>
/// 一个实际星级来源在本次写入中的结果。<see cref="After"/> 在失败路径来自重新读取，代表磁盘真实状态。
/// </summary>
public sealed record RatingSourceOutcome(
    XmpRatingSource Source,
    IFileRef File,
    XmpRatingSnapshot? Before,
    XmpRatingSnapshot? After,
    bool Written,
    bool NoChange,
    string? Error = null,
    string? CompensationError = null)
{
    public string DisplayName => File.Name;
}

/// <summary>一个文件在本次写入中的结果；<see cref="Sources"/> 包含它的内嵌来源与同名 sidecar。</summary>
public sealed record RatingFileOutcome(
    string FileName,
    IFileRef File,
    IReadOnlyList<RatingSourceOutcome> Sources,
    string? Error = null)
{
    public XmpRatingSnapshot? EmbeddedAfter =>
        Sources.FirstOrDefault(source => source.Source == XmpRatingSource.Embedded)?.After;

    public bool Written => Sources.Any(source => source.Written);
}

internal readonly record struct ConfirmedRevision(StorageRevision? Before, StorageRevision? After);

/// <summary>
/// 同组星级写入的结果。<see cref="Files"/> 按实际写入顺序排列；失败路径会把组内每个文件与其全部来源都列出来。
/// </summary>
public sealed record RatingWriteResult(
    string GroupId,
    int RequestedRating,
    RatingWriteOutcome Outcome,
    IReadOnlyList<RatingFileOutcome> Files,
    string? FailureReason = null)
{
    internal IReadOnlyDictionary<StorageItemId, IReadOnlyList<RatingSourceState>>? VerifiedSources { get; init; }

    internal IReadOnlyDictionary<StorageItemId, ConfirmedRevision>? ConfirmedRevisions { get; init; }

    internal bool ExternalRevisionMismatch { get; init; }

    internal IReadOnlyList<StorageItemId>? ExternallyChangedFiles { get; init; }

    public bool IsApplied => Outcome is RatingWriteOutcome.Applied or RatingWriteOutcome.NoChange;

    public bool AnyFileModified => Files.SelectMany(file => file.Sources).Any(source => source.Written);

    /// <summary>按策略快照与预检不存在任何可写文件目标（由协调器决定仅写库或报无可用写入来源）。</summary>
    public bool NoWritableFileTargets { get; init; }

    /// <summary>
    /// 本次失败是否只由容器不支持或只读造成（无 canonical XMP 包、格式/结构不支持、随机写能力不可用），
    /// 且没有任何磁盘修改。I/O 错误、外部修改冲突与补偿失败都不算。
    /// </summary>
    public bool IsUnsupportedOnlyFailure =>
        UnsupportedOnlyFailure && !IsApplied && !AnyFileModified;

    internal bool UnsupportedOnlyFailure { get; init; }
}

/// <summary>
/// 一次星级失败的完整载荷：结果/原因/是否 Partial 与原文对象一起传递，
/// 避免共享 <c>LastRatingWriteError</c> 被后发请求清空造成错误文案串台。
/// </summary>
public sealed record RatingWriteFailure(
    ImageFile File,
    int RequestedRating,
    RatingWriteOutcome? Outcome,
    string? Reason,
    bool IsPartial);

/// <summary>
/// 应用实例级的星级写入服务（无静态状态）。同一 <see cref="PhotoGroup.Id"/> 串行执行，
/// 实际物理来源集合按 STOR-09 进程级物理写锁互斥并在锁内复核。
/// </summary>
/// <remarks>
/// <para>写盘目标按组锁内冻结的 <see cref="RatingWritePolicySnapshot"/> 计算：已勾选通道内可安全写的内嵌文件、
/// 已勾选且已存在的 sidecar（原位最小区间写或受控 XML 原子整包替换），以及在满足条件时按需原子新建的最小 sidecar。
/// 未勾选通道与稳定不支持内嵌写的来源保留自身盘面真值，不连坐整组失败。</para>
/// <para>两个阶段：先对全部待写目标做只读预检，任一待写目标无法安全改写则在首次修改前整组失败；
/// 预检全部通过后才按固定写序提交。任一提交失败时按逆序用回执补偿已写来源。</para>
/// <para>成功前做写后双验证：重新发现实际来源集合（允许本次按需新建的 sidecar 出现），
/// 对已写目标逐个验证目标值，并在 <see cref="RatingWriteResult.VerifiedSources"/> 中返回组内全部实际来源真值。</para>
/// <para>快速连按时（例如 3→4→5），仍在排队等待的旧请求以 <see cref="RatingWriteOutcome.Superseded"/>
/// 返回且不写盘；已经开始物理写入的请求不会被取消，会完整走完或回滚。取消只在首次物理修改前生效。</para>
/// <para>结果为 <see cref="RatingWriteOutcome.Partial"/> 时逐来源重新读取磁盘真值，不宣称跨文件原子。</para>
/// </remarks>
public sealed class RatingService
{
    private readonly Func<IFileRef, IXmpRatingStore> _embeddedStoreFactory;
    private readonly Func<IFileRef, IXmpRatingStore> _sidecarStoreFactory;
    private readonly object _registryLock = new();
    private readonly Dictionary<string, GroupGate> _gates = new(StringComparer.Ordinal);
    private long _sequence;

    /// <summary>契约自检同步点：进入不可取消写盘区间后、首个来源提交前触发；生产为 null。</summary>
    internal Func<Task>? BeforeFirstCommitForTest { get; set; }

    /// <summary>契约自检同步点：两个来源提交之间触发；生产为 null。</summary>
    internal Func<Task>? BetweenSourceCommitsForTest { get; set; }

    /// <summary>契约自检同步点：写后双验证期间触发；生产为 null。</summary>
    internal Func<Task>? DuringVerifyForTest { get; set; }

    /// <summary>契约自检同步点：逆序补偿每个已写来源之前触发；生产为 null。</summary>
    internal Func<Task>? DuringRestoreForTest { get; set; }

    /// <summary>契约自检同步点：最终磁盘真值重读期间触发；生产为 null。</summary>
    internal Func<Task>? DuringReadTruthForTest { get; set; }

    /// <summary>契约自检同步点：来源预检 PrepareAsync 之前触发；生产为 null。</summary>
    internal Func<IFileRef, int, Task>? BeforePrepareSourceForTest { get; set; }

    /// <summary>契约自检同步点：提交完成、写后验证之前触发；生产为 null。</summary>
    internal Func<IFileRef, int, Task>? AfterCommitBeforeVerifyForTest { get; set; }

    public RatingService()
        : this(XmpRatingStoreFactory.Create, XmpRatingStoreFactory.CreateSidecar)
    {
    }

    /// <summary>测试/平台注入：内嵌与 sidecar 使用同一个工厂。</summary>
    public RatingService(Func<IFileRef, IXmpRatingStore> storeFactory)
        : this(storeFactory, storeFactory)
    {
    }

    public RatingService(
        Func<IFileRef, IXmpRatingStore> embeddedStoreFactory,
        Func<IFileRef, IXmpRatingStore> sidecarStoreFactory)
    {
        ArgumentNullException.ThrowIfNull(embeddedStoreFactory);
        ArgumentNullException.ThrowIfNull(sidecarStoreFactory);
        _embeddedStoreFactory = embeddedStoreFactory;
        _sidecarStoreFactory = sidecarStoreFactory;
    }

    private static RatingWritePolicySnapshot CreateDefaultPolicy(bool safeMode) =>
        new(
            SettingsCatalog.DefaultRatingSources,
            AutoCreateXmpSidecar: false,
            SafeSetRating: safeMode,
            DatabaseEnabled: false);

    public Task<RatingWriteResult> SetRatingAsync(
        PhotoGroup group,
        int rating,
        bool safeMode,
        RatingSidecarIndex? sidecarIndex = null,
        CancellationToken cancellationToken = default)
        => SetRatingAsync(
            group, rating, sidecarIndex, CreateDefaultPolicy(safeMode),
            expectedFileRevisions: null, cancellationToken);

    public Task<RatingWriteResult> SetRatingAsync(
        PhotoGroup group,
        int rating,
        RatingWritePolicySnapshot policy,
        RatingSidecarIndex? sidecarIndex = null,
        CancellationToken cancellationToken = default)
        => SetRatingAsync(
            group, rating, sidecarIndex, policy,
            expectedFileRevisions: null, cancellationToken);

    internal Task<RatingWriteResult> SetRatingAsync(
        PhotoGroup group,
        int rating,
        bool safeMode,
        RatingSidecarIndex? sidecarIndex,
        IReadOnlyDictionary<StorageItemId, IReadOnlyList<StorageRevision>>? expectedFileRevisions,
        CancellationToken cancellationToken = default)
        => SetRatingAsync(
            group, rating, sidecarIndex, CreateDefaultPolicy(safeMode),
            expectedFileRevisions, cancellationToken);

    internal async Task<RatingWriteResult> SetRatingAsync(
        PhotoGroup group,
        int rating,
        RatingSidecarIndex? sidecarIndex,
        RatingWritePolicySnapshot policy,
        IReadOnlyDictionary<StorageItemId, IReadOnlyList<StorageRevision>>? expectedFileRevisions,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(group);
        ArgumentNullException.ThrowIfNull(policy);
        // 核心全链路允许 -1（已拒绝）；UI 不提供该入口。
        if (rating is < -1 or > 5)
            throw new ArgumentOutOfRangeException(nameof(rating), rating, "XMP 星级必须在 -1 到 5 之间");

        var (gate, sequence) = Register(group.Id);
        var acquired = false;
        try
        {
            try
            {
                await gate.Semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
                acquired = true;
            }
            catch (OperationCanceledException)
            {
                return new RatingWriteResult(
                    group.Id, rating, RatingWriteOutcome.Canceled, [],
                    WithNoFilesModified(Strings.Reason.RatingCanceledBeforeWrite));
            }

            if (IsStale(gate, sequence))
            {
                return new RatingWriteResult(
                    group.Id, rating, RatingWriteOutcome.Superseded, [],
                    WithNoFilesModified(Strings.Reason.RatingSuperseded));
            }

            // sidecar 索引只服务列表读取；写入必须逐个文件核查当前磁盘，避免混合/陈旧索引漏写。
            _ = sidecarIndex;
            return await Task.Run(() => ApplyAsync(
                    group, rating, policy, gate, sequence, expectedFileRevisions, cancellationToken))
                .ConfigureAwait(false);
        }
        finally
        {
            if (acquired) gate.Semaphore.Release();
            Unregister(group.Id, gate);
        }
    }

    private async Task<RatingWriteResult> ApplyAsync(
        PhotoGroup group,
        int rating,
        RatingWritePolicySnapshot policy,
        GroupGate gate,
        long sequence,
        IReadOnlyDictionary<StorageItemId, IReadOnlyList<StorageRevision>>? expectedFileRevisions,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            SourceCollection collected;
            try
            {
                collected = await CollectSourcesAsync(group, policy, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return CanceledResult(group, rating);
            }
            catch (Exception exception)
            {
                return SourceReadFailedResult(group, rating, exception);
            }

            IDisposable physicalLock;
            try
            {
                physicalLock = await StorageWriteLock
                    .AcquireAsync(LockTargets(collected), cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return CanceledResult(group, rating);
            }

            using (physicalLock)
            {
                SourceCollection sources;
                try
                {
                    sources = await CollectSourcesAsync(group, policy, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return CanceledResult(group, rating);
                }
                catch (Exception exception)
                {
                    return SourceReadFailedResult(group, rating, exception);
                }

                // 等锁期间来源被增删或预期新建侧车出现时，按新目标集合重新收集加锁。
                if (!SameLockTargets(collected, sources)) continue;

                return await ApplyLockedAsync(
                        group, rating, policy, sources, gate, sequence, expectedFileRevisions, cancellationToken)
                    .ConfigureAwait(false);
            }
        }
    }

    private static IEnumerable<StorageItemId> LockTargets(SourceCollection collection)
    {
        foreach (var source in collection.Sources) yield return source.Target.StorageId;
        if (collection.ExpectedSidecarId is { } expected) yield return expected;
    }

    private static bool SameLockTargets(SourceCollection left, SourceCollection right)
    {
        var a = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in LockTargets(left)) a.Add(id.Value);
        var b = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in LockTargets(right)) b.Add(id.Value);
        return a.SetEquals(b);
    }

    private async Task<RatingWriteResult> ApplyLockedAsync(
        PhotoGroup group,
        int rating,
        RatingWritePolicySnapshot policy,
        SourceCollection collection,
        GroupGate gate,
        long sequence,
        IReadOnlyDictionary<StorageItemId, IReadOnlyList<StorageRevision>>? expectedFileRevisions,
        CancellationToken cancellationToken)
    {
        var externalRevisionMismatch = false;
        var externallyChangedFiles = new List<StorageItemId>();
        void MarkExternallyChanged(StorageItemId id)
        {
            if (!externallyChangedFiles.Contains(id)) externallyChangedFiles.Add(id);
        }

        var planned = new List<PlannedWrite>(collection.Sources.Count);
        var precheckErrors = new List<string>();
        var unsupportedOnlyFailure = true;
        var hasUnwrittenMember = false;
        var safeMode = policy.SafeSetRating;

        foreach (var source in collection.Sources)
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (source.Kind == XmpRatingSource.Sidecar)
                {
                    if (!policy.IsRatingSourceEnabled(RatingSourceIds.Sidecar)) continue;
                    await PrecheckSidecarTargetAsync(
                            source, rating, policy, planned, cancellationToken)
                        .ConfigureAwait(false);
                    continue;
                }

                // 内嵌来源
                var channel = RatingPolicySources.ChannelForEmbeddedFile(source.Target.Name);
                if (channel is null || !policy.IsRatingSourceEnabled(channel))
                {
                    hasUnwrittenMember = true;
                    continue;
                }

                if (!XmpRatingStoreFactory.CanWriteEmbedded(source.Target.Name) ||
                    source.Target.Capabilities.RandomAccessWrite == StorageCapability.Unsupported)
                {
                    hasUnwrittenMember = true;
                    continue;
                }

                await PrecheckEmbeddedTargetAsync(
                        source, rating, safeMode, expectedFileRevisions, planned,
                        markExternal: (id, mark) =>
                        {
                            externalRevisionMismatch = true;
                            MarkExternallyChanged(id);
                            return mark;
                        },
                        skipStable: () => hasUnwrittenMember = true,
                        cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return new RatingWriteResult(
                    group.Id, rating, RatingWriteOutcome.Canceled,
                    PlannedOutcomes(group, planned), WithNoFilesModified(Strings.Reason.RatingCanceledBeforeWrite));
            }
            catch (Exception exception)
            {
                precheckErrors.Add(FormatSourceDetail(source, Describe(exception)));
                if (!IsUnsupportedOnlyCandidate(source, exception)) unsupportedOnlyFailure = false;
            }
        }

        if (precheckErrors.Count > 0)
        {
            return new RatingWriteResult(
                group.Id,
                rating,
                RatingWriteOutcome.RolledBack,
                PlannedOutcomes(group, planned),
                Combine(
                    Strings.Reason.RatingPrecheckFailed(
                        string.Join(Strings.Pattern.ListSeparator, precheckErrors)),
                    Strings.Advice.NoFilesModified))
            {
                UnsupportedOnlyFailure = !externalRevisionMismatch && unsupportedOnlyFailure,
                ExternalRevisionMismatch = externalRevisionMismatch,
                ExternallyChangedFiles = externallyChangedFiles.Count > 0
                    ? (IReadOnlyList<StorageItemId>)externallyChangedFiles
                    : null,
            };
        }

        // 按需新建最小 sidecar：仅在无已有 sidecar、通道与开关均允许、归属无歧义且存在未写内嵌成员时触发。
        if (!collection.Sources.Any(source => source.Kind == XmpRatingSource.Sidecar) &&
            policy.IsAutoCreateXmpEffective &&
            policy.AllowAutoCreateSidecar &&
            hasUnwrittenMember &&
            collection.ExpectedSidecarId is { } expectedSidecarId &&
            collection.ExpectedSidecarFolder is { } expectedFolder &&
            collection.ExpectedSidecarName is { } expectedName &&
            expectedFolder.Capabilities.AtomicCreate == StorageCapability.Supported)
        {
            var bytes = MinimalXmpSidecarBuilder.BuildBytes(rating);
            var createSource = new RatingWriteSource(
                group.Representative,
                group.Representative.File,
                XmpRatingSource.Sidecar,
                store: null);
            planned.Add(PlannedWrite.CreateSidecar(
                createSource,
                expectedFolder,
                expectedName,
                expectedSidecarId,
                bytes,
                new XmpRatingSnapshot(XmpRatingState.Missing, null, XmpRatingSource.Sidecar),
                rating));
        }

        if (planned.Count == 0)
        {
            return new RatingWriteResult(
                group.Id,
                rating,
                RatingWriteOutcome.RolledBack,
                PlannedOutcomes(group, planned),
                Strings.Reason.RatingNoWritableSource)
            {
                NoWritableFileTargets = true,
                UnsupportedOnlyFailure = true,
            };
        }

        // 预检可能较慢，正式写盘前再确认一次：期间有更新的同组请求时直接让位。
        if (IsStale(gate, sequence))
        {
            return new RatingWriteResult(
                group.Id, rating, RatingWriteOutcome.Superseded, PlannedOutcomes(group, planned),
                WithNoFilesModified(Strings.Reason.RatingSuperseded));
        }

        if (cancellationToken.IsCancellationRequested)
        {
            return new RatingWriteResult(
                group.Id, rating, RatingWriteOutcome.Canceled,
                PlannedOutcomes(group, planned), WithNoFilesModified(Strings.Reason.RatingCanceledBeforeWrite));
        }

        // 物理写盘、写后双验证、逆序补偿与最终真值重读统一处于一个不可取消写盘区间：
        // 首个提交前入闸登记，直到最终真值重读结束才退出；关闭闸已停受理时零修改拒绝新写入。
        using var writeScope = DiskWriteTracker.TryBegin();
        if (writeScope is null)
        {
            return new RatingWriteResult(
                group.Id, rating, RatingWriteOutcome.Canceled,
                PlannedOutcomes(group, planned), WithNoFilesModified(Strings.Reason.RatingCanceledBeforeWrite));
        }

        var receipts = new List<CommitReceipt>();
        PlannedWrite? failedPlan = null;
        string? failedSourceError = null;
        string? failureReason = null;
        var firstCommitHookFired = false;

        foreach (var plan in planned)
        {
            if (plan.NoChange) continue;
            try
            {
                if (!firstCommitHookFired)
                {
                    firstCommitHookFired = true;
                    if (BeforeFirstCommitForTest is { } beforeFirstCommit)
                        await beforeFirstCommit().ConfigureAwait(false);
                }
                else if (BetweenSourceCommitsForTest is { } betweenCommits)
                {
                    await betweenCommits().ConfigureAwait(false);
                }

                CommitReceipt receipt;
                switch (plan.Kind)
                {
                    case WriteKind.InPlace:
                        var inPlace = await plan.Source.Store!
                            .CommitAsync(plan.Preparation!, CancellationToken.None)
                            .ConfigureAwait(false);
                        receipt = new CommitReceipt(plan)
                        {
                            InPlaceReceipt = inPlace,
                            AfterRevision = inPlace.Revision,
                            AfterSnapshot = inPlace.After,
                        };
                        receipts.Add(receipt);
                        if (inPlace.Failure is { } commitFailure)
                        {
                            failedPlan = plan;
                            failedSourceError = Strings.Reason.RatingWriteFailed;
                            failureReason = commitFailure;
                        }

                        break;

                    case WriteKind.SidecarReplace:
                        receipt = await CommitSidecarReplaceAsync(plan, safeMode).ConfigureAwait(false);
                        receipts.Add(receipt);
                        if (receipt.Failure is { } replaceFailure)
                        {
                            failedPlan = plan;
                            failedSourceError = Strings.Reason.RatingWriteFailed;
                            failureReason = replaceFailure;
                        }

                        break;

                    case WriteKind.SidecarCreate:
                        receipt = await CommitSidecarCreateAsync(plan).ConfigureAwait(false);
                        receipts.Add(receipt);
                        if (receipt.Failure is { } createFailure)
                        {
                            failedPlan = plan;
                            failedSourceError = Strings.Reason.RatingWriteFailed;
                            failureReason = createFailure;
                        }

                        break;

                    default:
                        throw new InvalidOperationException("未知的星级写入计划");
                }
            }
            catch (Exception exception)
            {
                failedPlan = plan;
                failedSourceError = Strings.Reason.RatingWriteFailed;
                failureReason = Describe(exception);
                if (exception is StorageException { Error: StorageError.ChangedExternally })
                {
                    externalRevisionMismatch = true;
                    MarkExternallyChanged(plan.Source.Target.StorageId);
                }

                break;
            }

            if (failureReason is not null) break;
        }

        // 全组成功前必须重读每个待写目标（含同值 NoChange）并重新发现来源集合：
        // 预检后新增/消失的 sidecar、写入期间被外部改动的同值来源都不允许以 Applied/NoChange 收尾。
        RatingVerification? verification = null;
        if (failureReason is null)
        {
            if (AfterCommitBeforeVerifyForTest is { } afterCommitBeforeVerify)
                await afterCommitBeforeVerify(group.Representative.File, rating).ConfigureAwait(false);

            verification = await VerifyAsync(
                    group, rating, policy, collection, planned, receipts)
                .ConfigureAwait(false);
            if (verification.Problems.Count > 0)
            {
                failureReason = string.Join(Strings.Pattern.ListSeparator, verification.Problems);
                failedPlan = verification.FailedPlan;
                failedSourceError = Strings.Reason.RatingVerifyMismatch;
                if (verification.ExternalRevisionMismatch)
                {
                    externalRevisionMismatch = true;
                    if (verification.ExternallyChangedFiles is { } verifyChanged)
                    {
                        foreach (var id in verifyChanged) MarkExternallyChanged(id);
                    }
                }
            }
        }

        if (failureReason is null)
        {
            var outcomes = BuildOutcomes(
                group, planned, receipts, compensationErrors: [], failedPlan: null, failedSourceError: null);
            var allNoChange = planned.All(item => item.NoChange);
            var confirmedRevisions = new Dictionary<StorageItemId, ConfirmedRevision>();
            foreach (var plan in planned)
            {
                if (plan.Kind != WriteKind.InPlace ||
                    plan.Source.Kind != XmpRatingSource.Embedded) continue;
                var receipt = FindReceipt(receipts, plan);
                StorageRevision? after = plan.NoChange
                    ? plan.Preparation!.Revision
                    : receipt?.AfterRevision;
                confirmedRevisions[plan.Source.Target.StorageId] =
                    new ConfirmedRevision(plan.Preparation!.Revision, after);
            }

            return new RatingWriteResult(
                group.Id,
                rating,
                allNoChange ? RatingWriteOutcome.NoChange : RatingWriteOutcome.Applied,
                outcomes)
            {
                VerifiedSources = verification!.VerifiedSources,
                ConfirmedRevisions = confirmedRevisions,
            };
        }

        var sourceSetChanged = verification is { SourceSetChanged: true };

        // 安全模式：逆序补偿已拿到回执的来源；关闭时保留已写来源的磁盘真值，不假装整组一致。
        var compensationErrors = new Dictionary<PlannedWrite, string>();
        if (safeMode)
        {
            for (var index = receipts.Count - 1; index >= 0; index--)
            {
                var receipt = receipts[index];
                try
                {
                    if (DuringRestoreForTest is { } duringRestore)
                        await duringRestore().ConfigureAwait(false);
                    await RestoreAsync(receipt).ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    compensationErrors[receipt.Plan] = Describe(exception);
                }
            }
        }

        // 提交阶段失败跳过写后 VerifyAsync 时，仍须复核实际来源集合是否发生非预期外部增删，
        // 避免期间外部新增/消失侧车被误报为干净的 RolledBack（EXIF-04）。
        if (!sourceSetChanged && verification is null)
        {
            sourceSetChanged = await HasUnexpectedSourceSetChangeOnFailureAsync(
                    group, policy, collection, failedPlan)
                .ConfigureAwait(false);
        }

        var (finalOutcomes, restorationUnverified) = await ReadTruthAsync(
                group, planned, receipts, compensationErrors, failedPlan, failedSourceError, verifyRestoration: safeMode)
            .ConfigureAwait(false);
        var isPartial = sourceSetChanged ||
            (receipts.Count > 0 && (!safeMode || compensationErrors.Count > 0 || restorationUnverified));
        var suffix = FailureSuffix(
            receipts.Count, safeMode, compensationErrors.Count > 0, sourceSetChanged, restorationUnverified);

        Dictionary<StorageItemId, ConfirmedRevision>? restoredRevisions = null;
        if (!isPartial && !externalRevisionMismatch && receipts.Count > 0 && safeMode)
        {
            // 已证实逐字节回滚恢复原值且无外部改动：回滚写盘本身会推进文件修改时间，
            // 在组锁内记录回滚后的自写修订，避免后续评分误判为外部修改。
            foreach (var plan in planned)
            {
                if (plan.Kind != WriteKind.InPlace ||
                    plan.Source.Kind != XmpRatingSource.Embedded) continue;
                var receipt = FindReceipt(receipts, plan);
                if (receipt is null || receipt.InPlaceReceipt is null || receipt.InPlaceReceipt.NoChange) continue;
                try
                {
                    var properties = await plan.Source.Target
                        .GetBasicPropertiesAsync(CancellationToken.None)
                        .ConfigureAwait(false);
                    if (properties.Exists && properties.Revision is { } restoredRevision)
                    {
                        restoredRevisions ??= new Dictionary<StorageItemId, ConfirmedRevision>();
                        restoredRevisions[plan.Source.Target.StorageId] =
                            new ConfirmedRevision(plan.Preparation!.Revision, restoredRevision);
                    }
                }
                catch
                {
                    // 读取失败时不强行更新，交由后续刷新处理。
                }
            }
        }

        return new RatingWriteResult(
            group.Id,
            rating,
            isPartial ? RatingWriteOutcome.Partial : RatingWriteOutcome.RolledBack,
            finalOutcomes,
            Combine(failureReason, suffix))
        {
            ConfirmedRevisions = restoredRevisions,
            ExternalRevisionMismatch = externalRevisionMismatch,
            ExternallyChangedFiles = externallyChangedFiles.Count > 0
                ? (IReadOnlyList<StorageItemId>)externallyChangedFiles
                : null,
        };
    }

    private async Task PrecheckEmbeddedTargetAsync(
        RatingWriteSource source,
        int rating,
        bool safeMode,
        IReadOnlyDictionary<StorageItemId, IReadOnlyList<StorageRevision>>? expectedFileRevisions,
        List<PlannedWrite> planned,
        Func<StorageItemId, bool, bool> markExternal,
        Action skipStable,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<StorageRevision>? expectedRevisions = null;
        if (expectedFileRevisions != null &&
            expectedFileRevisions.TryGetValue(source.Target.StorageId, out var candidate) &&
            candidate.Count > 0)
        {
            expectedRevisions = candidate;
        }

        if (expectedRevisions != null)
        {
            var properties = await source.Target
                .GetBasicPropertiesAsync(cancellationToken)
                .ConfigureAwait(false);
            if (!properties.Exists ||
                properties.Revision is not { } preRevision ||
                !MatchesAllRevisions(expectedRevisions, preRevision, source.Target.Profile.RevisionTimeTolerance))
            {
                markExternal(source.Target.StorageId, true);
                throw StorageException.ChangedExternally(source.Target.Name);
            }
        }

        // 不依赖内存里的读取结果：写入前重新枚举内嵌 XMP 目录，
        // 多份/扩展 XMP 无法证明唯一目标时拒绝，即使 canonical 缺 Rating 也不插入。
        var probe = await XmpRatingReader
            .ProbeEmbeddedAsync(source.Target, cancellationToken)
            .ConfigureAwait(false);
        if (probe.XmpDirectoryCount > 1)
        {
            throw new StorageException(
                StorageError.Unsupported,
                Strings.Reason.XmpMultiplePackets);
        }

        if (probe.HasExtendedXmp)
        {
            throw new StorageException(
                StorageError.Unsupported,
                Strings.Reason.XmpExtendedUnsupported);
        }

        if (probe.HasNullMeta)
        {
            throw new StorageException(
                StorageError.Unsupported,
                Strings.Reason.XmpEmpty);
        }

        if (BeforePrepareSourceForTest is { } beforePrepare)
            await beforePrepare(source.Target, rating).ConfigureAwait(false);

        if (source.Store is null)
            throw new StorageException(StorageError.Unsupported, Strings.Reason.RatingNoWritableSource);
        XmpRatingPreparation preparation;
        try
        {
            preparation = await source.Store!
                .PrepareAsync(rating, safeMode, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (StorageException exception)
            when (exception.Error == StorageError.Unsupported &&
                  CanSkipEmbeddedUnsupported(probe, exception))
        {
            if (expectedRevisions != null)
            {
                var properties = await source.Target
                    .GetBasicPropertiesAsync(cancellationToken)
                    .ConfigureAwait(false);
                if (!properties.Exists ||
                    properties.Revision is not { } afterRevision ||
                    !MatchesAllRevisions(
                        expectedRevisions, afterRevision, source.Target.Profile.RevisionTimeTolerance))
                {
                    markExternal(source.Target.StorageId, true);
                    throw StorageException.ChangedExternally(source.Target.Name);
                }
            }

            skipStable();
            return;
        }

        if (expectedRevisions != null &&
            (preparation.Revision is not { } preparationRevision ||
             !MatchesAllRevisions(expectedRevisions, preparationRevision, source.Target.Profile.RevisionTimeTolerance)))
        {
            markExternal(source.Target.StorageId, true);
            throw StorageException.ChangedExternally(source.Target.Name);
        }

        planned.Add(PlannedWrite.InPlace(source, preparation, preparation.Before));
    }

    private static bool CanSkipEmbeddedUnsupported(EmbeddedRatingProbe probe, StorageException exception)
    {
        if (probe.XmpDirectoryCount > 1 || probe.HasExtendedXmp || probe.HasNullMeta) return false;
        if (probe.Snapshot.State is XmpRatingState.Invalid
            or XmpRatingState.Unreadable
            or XmpRatingState.Conflict)
        {
            return false;
        }

        // 容器或包本身损坏、存在多个 XMP 候选属于异常失败，不得按“稳定不支持”静默跳过。
        string detail = exception.Message;
        if (detail.Contains(Strings.Reason.TiffInvalid, StringComparison.Ordinal) ||
            detail.Contains(Strings.Reason.TiffDirectoryDamaged, StringComparison.Ordinal) ||
            detail.Contains(Strings.Reason.TiffXmpInvalid, StringComparison.Ordinal) ||
            detail.Contains(Strings.Reason.HeifMultipleMetadata, StringComparison.Ordinal) ||
            detail.Contains(Strings.Reason.HeifStructureDamaged, StringComparison.Ordinal) ||
            detail.Contains(Strings.Reason.XmpInvalid, StringComparison.Ordinal) ||
            detail.Contains(Strings.Reason.XmpConflictInFile, StringComparison.Ordinal) ||
            detail.Contains(Strings.Reason.XmpMultiplePackets, StringComparison.Ordinal) ||
            detail.Contains(Strings.Reason.XmpExtendedUnsupported, StringComparison.Ordinal) ||
            detail.Contains(Strings.Reason.XmpEmpty, StringComparison.Ordinal))
        {
            return false;
        }

        // 未完成私有布局独占证明的 RAW 容器（如未覆盖的厂商私有 IFD/条带）：保守保持原图只读，交由侧车/数据库兜底。
        if (detail.Contains(TiffXmpContainerAdapter.UnprovenVendorLayoutPrefix, StringComparison.Ordinal))
            return true;

        if (probe.XmpDirectoryCount == 0)
            return detail.Contains(Strings.Reason.XmpMissingNoCreate, StringComparison.Ordinal) ||
                   detail.Contains(Strings.Reason.BigTiffUnsupported, StringComparison.Ordinal) ||
                   detail.Contains(Strings.Reason.HeifUnsupportedStructure, StringComparison.Ordinal);

        // 已有 canonical 包但缺 Rating 或局部空白不足：视为该文件不可内嵌写入，由侧车/数据库兜底。
        return detail.Contains(Strings.Reason.XmpNoInsertSpace, StringComparison.Ordinal) ||
               detail.Contains(Strings.Reason.XmpInsertLimited, StringComparison.Ordinal) ||
               detail.Contains(Strings.Reason.XmpNoEditSpace, StringComparison.Ordinal) ||
               detail.Contains(Strings.Reason.XmpEditLimited, StringComparison.Ordinal);
    }

    private async Task PrecheckSidecarTargetAsync(
        RatingWriteSource source,
        int rating,
        RatingWritePolicySnapshot policy,
        List<PlannedWrite> planned,
        CancellationToken cancellationToken)
    {
        var sidecar = source.Target;
        try
        {
            var preparation = await source.Store!
                .PrepareAsync(rating, policy.SafeSetRating, cancellationToken)
                .ConfigureAwait(false);
            planned.Add(PlannedWrite.InPlace(source, preparation, preparation.Before));
            return;
        }
        catch (StorageException exception) when (exception.Error == StorageError.Unsupported)
        {
            // 已有 sidecar 缺失 xmp:Rating 或局部空白不足：切换受控 XML 原子整包替换。
            if (sidecar.Capabilities.AtomicReplace != StorageCapability.Supported)
                throw;
            var replace = await PrepareSidecarReplaceForSourceAsync(source, rating, cancellationToken)
                .ConfigureAwait(false);
            planned.Add(replace);
        }
    }

    /// <summary>sidecar 受控整包替换预检需要一个归属占位；实际写出目标由调用方传入的 source 决定。</summary>
    private sealed record SidecarReplaceDraft(
        IFileRef Sidecar,
        StorageRevision? Revision,
        byte[] OriginalPacket,
        byte[] UpdatedPacket,
        XmpRatingSnapshot Before);

    private async Task<PlannedWrite> PrepareSidecarReplaceForSourceAsync(
        RatingWriteSource source,
        int rating,
        CancellationToken cancellationToken)
    {
        var draft = await ReadSidecarReplaceDraftAsync(source.Target, rating, cancellationToken)
            .ConfigureAwait(false);
        return PlannedWrite.ReplaceSidecar(
            source,
            draft.Revision,
            draft.OriginalPacket,
            draft.UpdatedPacket,
            draft.Before,
            rating);
    }

    private async Task<SidecarReplaceDraft> ReadSidecarReplaceDraftAsync(
        IFileRef sidecar,
        int rating,
        CancellationToken cancellationToken)
    {
        var properties = await sidecar.GetBasicPropertiesAsync(cancellationToken).ConfigureAwait(false);
        if (!properties.Exists)
            throw new StorageException(StorageError.ObjectGone, Strings.Reason.FileNotFound);
        if (properties.Size is null or 0)
            throw new StorageException(StorageError.Unsupported, Strings.Reason.SidecarEmpty);
        if (properties.Size > 64UL << 20)
            throw new StorageException(StorageError.Unsupported, Strings.Reason.SidecarTooLarge);

        byte[] originalPacket;
        await using (var stream = await sidecar.OpenMetadataReadAsync(cancellationToken).ConfigureAwait(false))
        using (var buffer = new MemoryStream(properties.Size is { } length ? (int)length : 0))
        {
            await stream.CopyToAsync(buffer, cancellationToken).ConfigureAwait(false);
            originalPacket = buffer.ToArray();
        }

        XmpRatingSnapshot before;
        try
        {
            before = XmpRatingReader.ReadPacket(originalPacket, XmpRatingSource.Sidecar);
        }
        catch (Exception exception) when (RatingSourceReader.IsContentCorruption(exception))
        {
            throw new StorageException(StorageError.Unsupported, Strings.Reason.XmpInvalid, exception);
        }

        if (before.State is XmpRatingState.Invalid
            or XmpRatingState.Unreadable
            or XmpRatingState.Conflict)
        {
            throw new StorageException(StorageError.Unsupported, Strings.Reason.XmpInvalid);
        }

        var edited = XmpDevelopEditor.ApplySidecarRatingEdit(originalPacket, rating);
        if (!edited.Succeeded || edited.Packet is null)
        {
            throw new StorageException(
                StorageError.Unsupported,
                edited.Error ?? Strings.Reason.XmpInsertLimited);
        }

        return new SidecarReplaceDraft(
            sidecar, properties.Revision, originalPacket, edited.Packet, before);
    }

    private async Task<CommitReceipt> CommitSidecarReplaceAsync(PlannedWrite plan, bool safeMode)
    {
        var target = plan.Source.Target;
        var original = plan.OriginalPacket!;
        var updated = plan.UpdatedPacket!;
        var properties = await target.GetBasicPropertiesAsync(CancellationToken.None).ConfigureAwait(false);
        if (!properties.Exists)
            throw new StorageException(StorageError.ObjectGone, Strings.Reason.FileNotFound);
        EnsureRevisionUnchanged(plan.BeforeRevision, properties.Revision, target);
        if (safeMode)
        {
            var current = await ReadAllBytesAsync(target, CancellationToken.None).ConfigureAwait(false);
            if (!current.AsSpan().SequenceEqual(original))
                throw StorageException.ChangedExternally(target.Name);
        }

        try
        {
            await target.AtomicWriteAsync(
                    async (stream, token) => await stream.WriteAsync(updated, token).ConfigureAwait(false),
                    plan.BeforeRevision,
                    CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            var landed = await TryReadAllBytesAsync(target).ConfigureAwait(false);
            if (landed is not null && landed.AsSpan().SequenceEqual(updated))
            {
                var afterSnapshot = TryParseSnapshot(landed, XmpRatingSource.Sidecar);
                return new CommitReceipt(plan)
                {
                    AfterRevision = await TryGetRevisionAsync(target).ConfigureAwait(false),
                    AfterSnapshot = afterSnapshot,
                    WrittenPacket = updated,
                    Failure = Describe(exception),
                };
            }

            throw WrapFailure(exception);
        }

        XmpRatingSnapshot parsed;
        StorageRevision? afterRevision;
        try
        {
            var readBack = await ReadAllBytesAsync(target, CancellationToken.None).ConfigureAwait(false);
            afterRevision = await TryGetRevisionAsync(target).ConfigureAwait(false);
            var verify = XmpDevelopEditor.VerifySidecarRatingPacket(original, readBack, plan.Rating);
            parsed = XmpRatingReader.ReadPacket(readBack, XmpRatingSource.Sidecar);
            if (!verify.Succeeded ||
                !IsSameRating(parsed, plan.Rating) ||
                !readBack.AsSpan().SequenceEqual(updated))
            {
                throw new StorageException(
                    StorageError.IoError, Strings.Rating.SidecarVerifyFailed(target.Name));
            }
        }
        catch (Exception exception)
        {
            bool restored = await TryRestoreSidecarReplaceAsync(
                    target, plan, updated, CancellationToken.None)
                .ConfigureAwait(false);
            if (restored) throw WrapFailure(exception);
            return new CommitReceipt(plan)
            {
                AfterRevision = await TryGetRevisionAsync(target).ConfigureAwait(false),
                AfterSnapshot = TryParseSnapshot(updated, XmpRatingSource.Sidecar),
                WrittenPacket = updated,
                Failure = Describe(exception),
            };
        }

        return new CommitReceipt(plan)
        {
            AfterRevision = afterRevision,
            AfterSnapshot = parsed,
            WrittenPacket = updated,
        };
    }

    private async Task<CommitReceipt> CommitSidecarCreateAsync(PlannedWrite plan)
    {
        var folder = plan.CreateFolder!;
        var name = plan.CreateName!;
        var bytes = plan.CreateBytes!;
        IFileRef created;
        try
        {
            created = await folder.CreateFileWithContentAsync(
                    name,
                    async (stream, token) => await stream.WriteAsync(bytes, token).ConfigureAwait(false),
                    CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            var current = await TryFindFileAsync(folder, name).ConfigureAwait(false);
            var landed = current is null ? null : await TryReadAllBytesAsync(current).ConfigureAwait(false);
            if (current is not null &&
                plan.ExpectedSidecarId is { } expectedId &&
                current.StorageId == expectedId &&
                landed is not null &&
                landed.AsSpan().SequenceEqual(bytes))
            {
                plan.Source.Target = current;
                return new CommitReceipt(plan)
                {
                    AfterRevision = await TryGetRevisionAsync(current).ConfigureAwait(false),
                    AfterSnapshot = TryParseSnapshot(landed, XmpRatingSource.Sidecar),
                    WrittenPacket = bytes,
                    Failure = Describe(exception),
                };
            }

            throw WrapFailure(exception);
        }

        plan.Source.Target = created;
        try
        {
            var props = await created.GetBasicPropertiesAsync(CancellationToken.None).ConfigureAwait(false);
            var readBack = await ReadAllBytesAsync(created, CancellationToken.None).ConfigureAwait(false);
            var snapshot = XmpRatingReader.ReadPacket(readBack, XmpRatingSource.Sidecar);
            if (!props.Exists || !IsSameRating(snapshot, plan.Rating) ||
                !readBack.AsSpan().SequenceEqual(bytes))
            {
                throw new StorageException(
                    StorageError.IoError, Strings.Rating.SidecarVerifyFailed(name));
            }

            return new CommitReceipt(plan)
            {
                AfterRevision = props.Revision,
                AfterSnapshot = snapshot,
                WrittenPacket = bytes,
            };
        }
        catch (Exception exception)
        {
            bool deleted = await TryDeleteCreatedSidecarAsync(
                    folder, name, plan.ExpectedSidecarId, created, bytes, CancellationToken.None)
                .ConfigureAwait(false);
            if (deleted) throw WrapFailure(exception);
            return new CommitReceipt(plan)
            {
                AfterRevision = await TryGetRevisionAsync(created).ConfigureAwait(false),
                AfterSnapshot = TryParseSnapshot(bytes, XmpRatingSource.Sidecar),
                WrittenPacket = bytes,
                Failure = Describe(exception),
            };
        }
    }

    private async Task RestoreAsync(CommitReceipt receipt)
    {
        var plan = receipt.Plan;
        switch (plan.Kind)
        {
            case WriteKind.InPlace:
                await plan.Source.Store!
                    .RestoreAsync(receipt.InPlaceReceipt!, CancellationToken.None)
                    .ConfigureAwait(false);
                break;

            case WriteKind.SidecarReplace:
                await RestoreSidecarReplaceAsync(plan, receipt).ConfigureAwait(false);
                break;

            case WriteKind.SidecarCreate:
                await RestoreSidecarCreateAsync(plan, receipt).ConfigureAwait(false);
                break;

            default:
                throw new InvalidOperationException("未知的星级写入计划");
        }
    }

    private async Task RestoreSidecarReplaceAsync(
        PlannedWrite plan,
        CommitReceipt receipt)
    {
        var target = plan.Source.Target;
        var properties = await target.GetBasicPropertiesAsync(CancellationToken.None).ConfigureAwait(false);
        if (!properties.Exists)
            throw new StorageException(StorageError.ObjectGone, Strings.Reason.FileNotFound);
        EnsureRevisionUnchanged(receipt.AfterRevision, properties.Revision, target);

        var current = await ReadAllBytesAsync(target, CancellationToken.None).ConfigureAwait(false);
        var written = receipt.WrittenPacket!;
        if (!current.AsSpan().SequenceEqual(written))
            throw StorageException.ChangedExternally(target.Name);

        await target.AtomicWriteAsync(
                async (stream, token) =>
                    await stream.WriteAsync(plan.OriginalPacket!, token).ConfigureAwait(false),
                properties.Revision,
                CancellationToken.None)
            .ConfigureAwait(false);

        var restored = await ReadAllBytesAsync(target, CancellationToken.None).ConfigureAwait(false);
        if (!restored.AsSpan().SequenceEqual(plan.OriginalPacket!))
            throw new StorageException(StorageError.IoError, Strings.Reason.XmpRestoreFailed);
        var snapshot = XmpRatingReader.ReadPacket(restored, XmpRatingSource.Sidecar);
        if (!SameSemantics(plan.BeforeSnapshot, snapshot))
            throw new StorageException(
                StorageError.IoError,
                Strings.Reason.RatingRestoreMismatch(Describe(snapshot)));
    }

    private async Task RestoreSidecarCreateAsync(
        PlannedWrite plan,
        CommitReceipt receipt)
    {
        var folder = plan.CreateFolder!;
        var name = plan.CreateName!;
        var current = await folder.FindFileAsync(name, CancellationToken.None).ConfigureAwait(false);
        if (current is null)
            throw new StorageException(StorageError.ObjectGone, Strings.Reason.RatingSourceMissing);
        if (plan.ExpectedSidecarId is { } expectedId && current.StorageId != expectedId)
            throw StorageException.ChangedExternally(name);

        var properties = await current.GetBasicPropertiesAsync(CancellationToken.None).ConfigureAwait(false);
        if (!properties.Exists)
            throw new StorageException(StorageError.ObjectGone, Strings.Reason.RatingSourceMissing);
        EnsureRevisionUnchanged(receipt.AfterRevision, properties.Revision, current);

        var bytes = await ReadAllBytesAsync(current, CancellationToken.None).ConfigureAwait(false);
        if (!bytes.AsSpan().SequenceEqual(receipt.WrittenPacket!))
            throw StorageException.ChangedExternally(name);

        await current.DeleteAsync(CancellationToken.None).ConfigureAwait(false);
        var remaining = await folder.FindFileAsync(name, CancellationToken.None).ConfigureAwait(false);
        if (remaining is not null)
            throw new StorageException(StorageError.IoError, Strings.Reason.XmpRestoreFailed);
    }

    private async Task<bool> TryRestoreSidecarReplaceAsync(
        IFileRef target,
        PlannedWrite plan,
        byte[] expectedWritten,
        CancellationToken cancellationToken)
    {
        try
        {
            var properties = await target.GetBasicPropertiesAsync(cancellationToken).ConfigureAwait(false);
            if (!properties.Exists) return false;
            var current = await ReadAllBytesAsync(target, cancellationToken).ConfigureAwait(false);
            if (!current.AsSpan().SequenceEqual(expectedWritten)) return false;
            await target.AtomicWriteAsync(
                    async (stream, token) =>
                        await stream.WriteAsync(plan.OriginalPacket!, token).ConfigureAwait(false),
                    properties.Revision,
                    cancellationToken)
                .ConfigureAwait(false);
            var restored = await ReadAllBytesAsync(target, CancellationToken.None).ConfigureAwait(false);
            return restored.AsSpan().SequenceEqual(plan.OriginalPacket!);
        }
        catch
        {
            return false;
        }
    }

    private static async Task<bool> TryDeleteCreatedSidecarAsync(
        IFolderRef folder,
        string sidecarName,
        StorageItemId? expectedId,
        IFileRef created,
        byte[] expectedBytes,
        CancellationToken cancellationToken)
    {
        try
        {
            var current = await folder.FindFileAsync(sidecarName, cancellationToken).ConfigureAwait(false);
            if (current is null) return false;
            if (expectedId is { } id && current.StorageId != id) return false;
            if (current.StorageId != created.StorageId) return false;
            var properties = await current.GetBasicPropertiesAsync(cancellationToken).ConfigureAwait(false);
            if (!properties.Exists) return false;
            var actual = await ReadAllBytesAsync(current, cancellationToken).ConfigureAwait(false);
            if (!actual.AsSpan().SequenceEqual(expectedBytes)) return false;
            await current.DeleteAsync(cancellationToken).ConfigureAwait(false);
            var remaining = await folder.FindFileAsync(sidecarName, CancellationToken.None).ConfigureAwait(false);
            return remaining is null;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 写入后的整组校验：重新发现实际来源集合，允许本次按需新建的 sidecar 出现，
    /// 对已写目标逐个回读校验目标值；未勾选或稳定不支持来源如实保留其自身盘面真值。
    /// </summary>
    private async Task<RatingVerification> VerifyAsync(
        PhotoGroup group,
        int rating,
        RatingWritePolicySnapshot policy,
        SourceCollection before,
        List<PlannedWrite> planned,
        List<CommitReceipt> receipts)
    {
        if (DuringVerifyForTest is { } duringVerify)
            await duringVerify().ConfigureAwait(false);

        var problems = new List<string>();
        PlannedWrite? failed = null;
        var externallyChanged = new List<StorageItemId>();
        void MarkExternallyChanged(StorageItemId id)
        {
            if (!externallyChanged.Contains(id)) externallyChanged.Add(id);
        }

        SourceCollection current;
        try
        {
            current = await CollectSourcesAsync(group, policy, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            return new RatingVerification(
                [Strings.Reason.RatingEnumerateAfterWriteFailed(Describe(exception))], null, SourceSetChanged: true);
        }

        var plannedByKey = new Dictionary<string, PlannedWrite>(StringComparer.Ordinal);
        foreach (var plan in planned) plannedByKey[SourceKey(plan.Source)] = plan;
        var currentByKey = new Dictionary<string, RatingWriteSource>(StringComparer.Ordinal);
        foreach (var source in current.Sources) currentByKey[SourceKey(source)] = source;

        var beforeKeys = new HashSet<string>(
            before.Sources.Select(SourceKey), StringComparer.Ordinal);
        var allowedAddedKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var plan in planned)
        {
            if (plan.Kind == WriteKind.SidecarCreate && !beforeKeys.Contains(SourceKey(plan.Source)))
                allowedAddedKeys.Add(SourceKey(plan.Source));
        }

        var sourceSetChanged = false;
        foreach (var key in beforeKeys)
        {
            if (currentByKey.ContainsKey(key)) continue;
            sourceSetChanged = true;
            var vanishedPlan = plannedByKey.GetValueOrDefault(key);
            string displayName = vanishedPlan?.Source.DisplayName
                ?? key[(key.IndexOf('|') + 1)..];
            problems.Add(Strings.Reason.RatingSourceVanished(displayName));
            failed ??= vanishedPlan;
        }

        foreach (var source in current.Sources)
        {
            string key = SourceKey(source);
            if (beforeKeys.Contains(key) || allowedAddedKeys.Contains(key)) continue;
            sourceSetChanged = true;
            problems.Add(Strings.Reason.RatingSourceAdded(source.DisplayName));
            failed ??= plannedByKey.GetValueOrDefault(key);
        }

        var confirmed = new Dictionary<string, RatingSourceState>(StringComparer.Ordinal);
        foreach (var source in current.Sources)
        {
            string key = SourceKey(source);
            var plan = plannedByKey.GetValueOrDefault(key);
            if (plan is null)
            {
                XmpRatingSnapshot snapshot;
                try
                {
                    snapshot = source.Store is not null
                        ? await source.Store.ReadAsync(CancellationToken.None).ConfigureAwait(false)
                        : source.Kind == XmpRatingSource.Embedded
                            ? await RatingSourceReader.ReadEmbeddedAsync(
                                    source.Target, CancellationToken.None)
                                .ConfigureAwait(false)
                            : XmpRatingSnapshot.Missing(source.Kind);
                }
                catch (Exception exception)
                {
                    // 未勾选/未写来源如实保留其盘面真值；读不进来以 Unreadable 呈现，不连坐已写目标。
                    snapshot = XmpRatingSnapshot.Unreadable(
                        source.Kind,
                        Strings.Reason.RatingSourceRereadFailed(
                            source.DisplayName, WithoutSourcePrefix(source, Describe(exception))));
                }

                bool stableUnsupported = false;
                if (source.Kind == XmpRatingSource.Embedded)
                {
                    stableUnsupported = await IsUnwrittenEmbeddedStableAsync(source, snapshot)
                        .ConfigureAwait(false);
                }

                confirmed[key] = new RatingSourceState(source.Kind, source.Target, snapshot, stableUnsupported);
                continue;
            }

            // 已进入本次写入集合的目标：逐项回读并复核修订与目标值。
            XmpRatingSnapshot actual;
            try
            {
                var receipt = FindReceipt(receipts, plan);
                if (plan.Kind == WriteKind.InPlace)
                {
                    var preparation = plan.Preparation!;
                    if (plan.NoChange)
                    {
                        var properties = await plan.Source.Target
                            .GetBasicPropertiesAsync(CancellationToken.None)
                            .ConfigureAwait(false);
                        if (!properties.Exists || StorageRevisionTolerance.IsChanged(
                                preparation.Revision, properties.Revision,
                                plan.Source.Target.Profile.RevisionTimeTolerance))
                        {
                            problems.Add(Strings.Reason.RatingSourceChanged(plan.Source.DisplayName));
                            MarkExternallyChanged(plan.Source.Target.StorageId);
                            failed ??= plan;
                            continue;
                        }
                    }
                    else if (receipt is { AfterRevision: { } writtenRevision })
                    {
                        var properties = await plan.Source.Target
                            .GetBasicPropertiesAsync(CancellationToken.None)
                            .ConfigureAwait(false);
                        if (!properties.Exists || StorageRevisionTolerance.IsChanged(
                                writtenRevision, properties.Revision,
                                plan.Source.Target.Profile.RevisionTimeTolerance))
                        {
                            problems.Add(Strings.Reason.RatingSourceChanged(plan.Source.DisplayName));
                            MarkExternallyChanged(plan.Source.Target.StorageId);
                            failed ??= plan;
                            continue;
                        }
                    }

                    actual = await plan.Source.Store!
                        .ReadAsync(CancellationToken.None)
                        .ConfigureAwait(false);
                    if (!IsSameRating(actual, rating))
                    {
                        problems.Add(Strings.Reason.RatingSourceValueMismatch(
                                plan.Source.DisplayName, Describe(actual), DescribeTarget(rating)));
                        failed ??= plan;
                        continue;
                    }
                }
                else
                {
                    var properties = await source.Target
                        .GetBasicPropertiesAsync(CancellationToken.None)
                        .ConfigureAwait(false);
                    if (!properties.Exists)
                    {
                        problems.Add(Strings.Reason.RatingSourceVanished(source.DisplayName));
                        sourceSetChanged = true;
                        failed ??= plan;
                        continue;
                    }

                    if (receipt?.AfterRevision is { } writtenRevision &&
                        StorageRevisionTolerance.IsChanged(
                            writtenRevision, properties.Revision,
                            source.Target.Profile.RevisionTimeTolerance))
                    {
                        problems.Add(Strings.Reason.RatingSourceChanged(source.DisplayName));
                        MarkExternallyChanged(source.Target.StorageId);
                        failed ??= plan;
                        continue;
                    }

                    var bytes = await ReadAllBytesAsync(source.Target, CancellationToken.None)
                        .ConfigureAwait(false);
                    if (plan.Kind == WriteKind.SidecarReplace)
                    {
                        var verify = XmpDevelopEditor.VerifySidecarRatingPacket(
                            plan.OriginalPacket!, bytes, rating);
                        if (!verify.Succeeded || !bytes.AsSpan().SequenceEqual(plan.UpdatedPacket!))
                        {
                            problems.Add(Strings.Reason.RatingSourceValueMismatch(
                                    source.DisplayName,
                                    verify.Error ?? DescribeTarget(rating),
                                    DescribeTarget(rating)));
                            failed ??= plan;
                            continue;
                        }
                    }
                    else if (!bytes.AsSpan().SequenceEqual(plan.CreateBytes!))
                    {
                        problems.Add(Strings.Reason.RatingSourceValueMismatch(
                                source.DisplayName,
                                Strings.Rating.StateInvalidRating,
                                DescribeTarget(rating)));
                        failed ??= plan;
                        continue;
                    }

                    actual = XmpRatingReader.ReadPacket(bytes, XmpRatingSource.Sidecar);
                    if (!IsSameRating(actual, rating))
                    {
                        problems.Add(Strings.Reason.RatingSourceValueMismatch(
                                source.DisplayName, Describe(actual), DescribeTarget(rating)));
                        failed ??= plan;
                        continue;
                    }
                }
            }
            catch (Exception exception)
            {
                problems.Add(Strings.Reason.RatingSourceRereadFailed(
                        plan.Source.DisplayName, WithoutSourcePrefix(plan.Source, Describe(exception))));
                failed ??= plan;
                continue;
            }

            bool stable = false;
            if (source.Kind == XmpRatingSource.Embedded)
                stable = await IsUnwrittenEmbeddedStableAsync(source, actual).ConfigureAwait(false);
            confirmed[key] = new RatingSourceState(source.Kind, source.Target, actual, stable);
        }

        IReadOnlyDictionary<StorageItemId, IReadOnlyList<RatingSourceState>>? verifiedSources = null;
        if (problems.Count == 0)
        {
            var map = new Dictionary<StorageItemId, IReadOnlyList<RatingSourceState>>();
            foreach (var pair in current.Owners)
            {
                var list = new List<RatingSourceState>(pair.Value.Count);
                foreach (var source in pair.Value)
                {
                    if (confirmed.TryGetValue(SourceKey(source), out var state))
                        list.Add(state);
                }

                map[pair.Key] = list;
            }

            verifiedSources = map;
        }

        return new RatingVerification(
            problems,
            failed,
            verifiedSources,
            sourceSetChanged,
            externallyChanged.Count > 0,
            externallyChanged.Count > 0 ? externallyChanged : null);
    }

    private static async Task<bool> IsUnwrittenEmbeddedStableAsync(
        RatingWriteSource source,
        XmpRatingSnapshot snapshot)
    {
        if (!XmpRatingStoreFactory.CanWriteEmbedded(source.Target.Name)) return true;
        if (snapshot.State is XmpRatingState.Invalid
            or XmpRatingState.Unreadable
            or XmpRatingState.Conflict)
        {
            return false;
        }

        if (snapshot.State is XmpRatingState.Rated or XmpRatingState.Rejected) return false;
        try
        {
            var probe = await XmpRatingReader
                .ProbeEmbeddedAsync(source.Target, CancellationToken.None)
                .ConfigureAwait(false);
            return probe.XmpDirectoryCount == 0;
        }
        catch
        {
            return false;
        }
    }

    private static CommitReceipt? FindReceipt(
        List<CommitReceipt> receipts,
        PlannedWrite plan)
    {
        foreach (var item in receipts)
        {
            if (ReferenceEquals(item.Plan, plan)) return item;
        }

        return null;
    }

    private static bool MatchesAllRevisions(
        IReadOnlyList<StorageRevision> expected,
        StorageRevision actual,
        TimeSpan tolerance)
    {
        foreach (var revision in expected)
        {
            if (!revision.Matches(actual, tolerance)) return false;
        }

        return true;
    }

    private static void EnsureRevisionUnchanged(
        StorageRevision? expected,
        StorageRevision? current,
        IFileRef target)
    {
        if (StorageRevisionTolerance.IsChanged(
                expected, current, target.Profile.RevisionTimeTolerance))
        {
            throw StorageException.ChangedExternally(target.Name);
        }
    }

    private static RatingWriteResult CanceledResult(PhotoGroup group, int rating) =>
        new(group.Id, rating, RatingWriteOutcome.Canceled, [], WithNoFilesModified(Strings.Reason.RatingCanceledBeforeWrite));

    private static RatingWriteResult SourceReadFailedResult(PhotoGroup group, int rating, Exception exception) =>
        new(
            group.Id,
            rating,
            RatingWriteOutcome.RolledBack,
            PlannedOutcomes(group, []),
            Combine(Strings.Reason.RatingSourceReadFailed(Describe(exception)), Strings.Advice.NoFilesModified))
        {
            // 来源发现/目录枚举失败（含目录不支持枚举）属于保守拒写，不得按“全文件稳定不支持”静默越过潜在侧车只写数据库。
            UnsupportedOnlyFailure = false,
        };

    private static string SourceKey(RatingWriteSource source) =>
        (source.Kind == XmpRatingSource.Embedded ? "E|" : "S|") + source.Target.StorageId.Value;

    private static bool IsSameRating(XmpRatingSnapshot snapshot, int rating) =>
        rating == -1
            ? snapshot.State == XmpRatingState.Rejected
            : snapshot.State == XmpRatingState.Rated && snapshot.Value == rating;

    private static string DescribeTarget(int rating) =>
        rating == -1 ? Strings.Rating.StateRejectedWithValue : Strings.Format.StarCount(rating);

    private async Task<SourceCollection> CollectSourcesAsync(
        PhotoGroup group,
        RatingWritePolicySnapshot policy,
        CancellationToken cancellationToken)
    {
        var sources = new List<RatingWriteSource>(group.Files.Count + 1);
        var owners = new Dictionary<StorageItemId, List<RatingWriteSource>>();
        var sidecars = new Dictionary<StorageItemId, RatingWriteSource>();
        var catalog = new SidecarFolderCatalog();
        var ordered = OrderFiles(group);

        foreach (var image in ordered)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (IsProtocolOnly(image)) continue;
            IXmpRatingStore? store = null;
            try
            {
                store = _embeddedStoreFactory(image.File);
            }
            catch (StorageException exception) when (exception.Error == StorageError.Unsupported)
            {
                // 不支持内嵌写的格式仍是实际只读来源，写盘计划会跳过它并由侧车/数据库承接。
            }

            var source = new RatingWriteSource(image, image.File, XmpRatingSource.Embedded, store);
            sources.Add(source);
            owners.Add(image.File.StorageId, [source]);
        }

        foreach (var image in ordered)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (IsProtocolOnly(image)) continue;
            var parent = await image.File.GetParentAsync(cancellationToken).ConfigureAwait(false);
            if (parent is null) continue;
            var candidates = await catalog
                .FindSidecarsForWriteAsync(parent, image.File.Name, cancellationToken)
                .ConfigureAwait(false);
            if (candidates.Count > 1)
            {
                // 同一照片出现多个无法唯一归属的 sidecar 候选（大小写扩展名变体或不同文档 ID 的同名项）：
                // 不猜测挑选、不漏写，整组在首次物理修改前拒写。
                throw new StorageException(
                    StorageError.ChangedExternally,
                    XmpSidecarDiscovery.AmbiguousSidecarReason);
            }

            if (candidates.Count == 0) continue;
            var sidecar = candidates[0];
            if (!sidecars.TryGetValue(sidecar.StorageId, out var source))
            {
                source = new RatingWriteSource(image, sidecar, XmpRatingSource.Sidecar, _sidecarStoreFactory(sidecar));
                sidecars.Add(sidecar.StorageId, source);
                sources.Add(source);
            }

            owners[image.File.StorageId].Add(source);
        }

        StorageItemId? expectedSidecarId = null;
        string? expectedSidecarName = null;
        IFolderRef? expectedSidecarFolder = null;
        if (sources.All(source => source.Kind != XmpRatingSource.Sidecar) &&
            policy.IsAutoCreateXmpEffective &&
            policy.AllowAutoCreateSidecar &&
            !IsProtocolOnly(group.Representative))
        {
            try
            {
                var parent = await group.Representative.File
                    .GetParentAsync(cancellationToken)
                    .ConfigureAwait(false);
                if (parent is not null &&
                    parent.Capabilities.AtomicCreate == StorageCapability.Supported)
                {
                    var name = XmpRatingReader.SidecarName(group.Representative.Name);
                    expectedSidecarId = StorageWriteLock.GetChildStorageId(parent, name);
                    expectedSidecarName = name;
                    expectedSidecarFolder = parent;
                }
            }
            catch (StorageException exception) when (exception.Error == StorageError.Unsupported)
            {
                // 非本地目录无法预期子文件身份：不计划自动新建。
            }
        }

        return new SourceCollection(
            sources, owners, expectedSidecarId, expectedSidecarName, expectedSidecarFolder);
    }

    private static bool IsProtocolOnly(ImageFile image) =>
        image.RatingSources.Count > 0 &&
        image.RatingSources.All(source => source.Source == XmpRatingSource.Protocol);

    private static List<RatingFileOutcome> BuildOutcomes(
        PhotoGroup group,
        List<PlannedWrite> planned,
        List<CommitReceipt> receipts,
        Dictionary<PlannedWrite, string> compensationErrors,
        PlannedWrite? failedPlan,
        string? failedSourceError)
    {
        var sourceOutcomes = new Dictionary<PlannedWrite, RatingSourceOutcome>();
        foreach (var plan in planned)
        {
            var receipt = FindReceipt(receipts, plan);
            var written = receipt is not null && receipt.InPlaceReceipt?.NoChange != true;
            var after = receipt?.AfterSnapshot ?? plan.BeforeSnapshot;
            var error = ReferenceEquals(plan, failedPlan) ? failedSourceError : null;
            compensationErrors.TryGetValue(plan, out var compensationError);
            sourceOutcomes[plan] = new RatingSourceOutcome(
                plan.Source.Kind,
                plan.Source.Target,
                plan.BeforeSnapshot,
                after,
                written,
                plan.NoChange,
                error,
                compensationError);
        }

        return GroupOutcomes(group, sourceOutcomes);
    }

    private async Task<bool> HasUnexpectedSourceSetChangeOnFailureAsync(
        PhotoGroup group,
        RatingWritePolicySnapshot policy,
        SourceCollection before,
        PlannedWrite? failedPlan)
    {
        SourceCollection current;
        try
        {
            current = await CollectSourcesAsync(group, policy, CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            return true;
        }

        var beforeKeys = new HashSet<string>(before.Sources.Select(SourceKey), StringComparer.Ordinal);
        var currentKeys = new HashSet<string>(current.Sources.Select(SourceKey), StringComparer.Ordinal);
        string? failedKey = failedPlan is not null ? SourceKey(failedPlan.Source) : null;

        foreach (var key in currentKeys)
        {
            if (!beforeKeys.Contains(key)) return true;
        }

        foreach (var key in beforeKeys)
        {
            if (currentKeys.Contains(key)) continue;
            if (failedKey is not null && string.Equals(key, failedKey, StringComparison.Ordinal))
                continue;
            return true;
        }

        return false;
    }

    private async Task<(List<RatingFileOutcome> Outcomes, bool RestorationUnverified)> ReadTruthAsync(
        PhotoGroup group,
        List<PlannedWrite> planned,
        List<CommitReceipt> receipts,
        Dictionary<PlannedWrite, string> compensationErrors,
        PlannedWrite? failedPlan,
        string? failedSourceError,
        bool verifyRestoration)
    {
        if (DuringReadTruthForTest is { } duringReadTruth)
            await duringReadTruth().ConfigureAwait(false);

        var sourceOutcomes = new Dictionary<PlannedWrite, RatingSourceOutcome>();
        var restorationUnverified = false;
        foreach (var plan in planned)
        {
            var receipt = FindReceipt(receipts, plan);
            var written = receipt is not null && receipt.InPlaceReceipt?.NoChange != true;
            string? error = ReferenceEquals(plan, failedPlan) ? failedSourceError : null;
            XmpRatingSnapshot? after = null;
            var readFailed = false;
            string? rereadError = null;
            try
            {
                after = await ReadTargetTruthAsync(plan).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                readFailed = true;
                rereadError = Strings.Reason.RatingSourceRereadFailed(
                    plan.Source.DisplayName, WithoutSourcePrefix(plan.Source, Describe(exception)));
                error = Combine(error, rereadError);
            }

            compensationErrors.TryGetValue(plan, out var compensationError);
            if (verifyRestoration && written)
            {
                if (readFailed || after is null)
                {
                    // 恢复后无法重读就不能证明已还原到写入前状态。
                    restorationUnverified = true;
                    compensationError ??= rereadError ?? Strings.Reason.RatingSourceMissing;
                }
                else if (compensationError is null && !SameSemantics(plan.BeforeSnapshot, after.Value))
                {
                    compensationError = Strings.Reason.RatingRestoreMismatch(Describe(after));
                    restorationUnverified = true;
                }
                else if (compensationError is not null)
                {
                    restorationUnverified = true;
                }
            }

            sourceOutcomes[plan] = new RatingSourceOutcome(
                plan.Source.Kind,
                plan.Source.Target,
                plan.BeforeSnapshot,
                after,
                written,
                plan.NoChange,
                error,
                compensationError);
        }

        return (GroupOutcomes(group, sourceOutcomes), restorationUnverified);
    }

    private static async Task<XmpRatingSnapshot> ReadTargetTruthAsync(PlannedWrite plan)
    {
        switch (plan.Kind)
        {
            case WriteKind.InPlace:
                return await plan.Source.Store!
                    .ReadAsync(CancellationToken.None)
                    .ConfigureAwait(false);

            case WriteKind.SidecarReplace:
                return (await RatingSourceReader
                        .ReadSidecarAsync(plan.Source.Target, CancellationToken.None)
                        .ConfigureAwait(false))
                    .Snapshot;

            case WriteKind.SidecarCreate:
            {
                var current = await plan.CreateFolder!
                    .FindFileAsync(plan.CreateName!, CancellationToken.None)
                    .ConfigureAwait(false);
                if (current is null)
                    return XmpRatingSnapshot.Missing(XmpRatingSource.Sidecar);
                return (await RatingSourceReader
                        .ReadSidecarAsync(current, CancellationToken.None)
                        .ConfigureAwait(false))
                    .Snapshot;
            }

            default:
                throw new InvalidOperationException("未知的星级写入计划");
        }
    }

    private static List<RatingFileOutcome> GroupOutcomes(
        PhotoGroup group,
        Dictionary<PlannedWrite, RatingSourceOutcome> sourceOutcomes)
    {
        var results = new List<RatingFileOutcome>(group.Files.Count);
        foreach (var image in OrderFiles(group))
        {
            var outcomes = sourceOutcomes
                .Where(item => ReferenceEquals(item.Key.Source.Owner, image))
                .OrderBy(item => item.Key.Source.Kind == XmpRatingSource.Embedded ? 0 : 1)
                .Select(item => item.Value)
                .ToArray();
            results.Add(new RatingFileOutcome(image.Name, image.File, outcomes));
        }

        return results;
    }

    private static List<RatingFileOutcome> PlannedOutcomes(
        PhotoGroup group,
        List<PlannedWrite> planned)
    {
        var outcomes = new Dictionary<PlannedWrite, RatingSourceOutcome>();
        foreach (var plan in planned)
        {
            outcomes[plan] = new RatingSourceOutcome(
                plan.Source.Kind,
                plan.Source.Target,
                plan.BeforeSnapshot,
                plan.BeforeSnapshot,
                Written: false,
                plan.NoChange);
        }

        return GroupOutcomes(group, outcomes);
    }

    /// <summary>代表文件（通常是主格式）先写，其余保持组内顺序。</summary>
    private static ImageFile[] OrderFiles(PhotoGroup group)
    {
        if (group.Files.Count <= 1) return group.Files.ToArray();
        return group.Files
            .OrderBy(file => ReferenceEquals(file, group.Representative) ? 0 : 1)
            .ToArray();
    }

    private static bool SameSemantics(XmpRatingSnapshot left, XmpRatingSnapshot right) =>
        left.State == right.State && left.Value == right.Value;

    /// <summary>
    /// 失败结果的现状补充。部分写入时提示条会按 Partial 自动附加「部分来源星级可能不一致」，
    /// 这里不再重复；补偿失败时改用更具体的检查提示。
    /// </summary>
    private static string? FailureSuffix(
        int receiptCount,
        bool safeMode,
        bool compensationFailed,
        bool sourceSetChanged,
        bool restorationUnverified)
    {
        if (receiptCount == 0)
            return sourceSetChanged ? Strings.Advice.PartialRatingInconsistent : Strings.Advice.NoFilesModified;
        if (!safeMode) return Strings.Advice.PartialRatingInconsistent;
        if (compensationFailed || restorationUnverified) return Strings.Advice.PartialRatingInconsistentCheck;
        return sourceSetChanged ? Strings.Advice.PartialRatingInconsistent : Strings.Advice.ChangesReverted;
    }

    private static string? Combine(string? first, string? second)
    {
        if (string.IsNullOrEmpty(first)) return second;
        if (string.IsNullOrEmpty(second)) return first;
        return first + Strings.Pattern.ListSeparator + second;
    }

    private static string Describe(XmpRatingSnapshot? snapshot) => snapshot switch
    {
        null => Strings.Rating.StateUnknown,
        { State: XmpRatingState.Rated } value => Strings.Format.StarCount(value.Value ?? 0),
        { State: XmpRatingState.Rejected } => Strings.Rating.StateRejectedWithValue,
        { State: XmpRatingState.Missing } => Strings.Rating.StateMissing,
        { State: XmpRatingState.Unreadable } value => value.Error ?? Strings.Rating.StateSourceUnreadable,
        { State: XmpRatingState.Conflict } => Strings.Reason.XmpConflictInFile,
        _ => Strings.Rating.StateInvalidRating,
    };

    private static string Describe(Exception exception) => Platform.StatusMessages.ReasonFor(exception);

    private static string FormatSourceDetail(RatingWriteSource source, string detail) =>
        Strings.Pattern.ItemDetail(source.DisplayName, WithoutSourcePrefix(source, detail));

    /// <summary>失败原因后补充「未修改任何文件」，与提示条共用同一现状补充令牌。</summary>
    private static string WithNoFilesModified(string reason) =>
        Combine(reason, Strings.Advice.NoFilesModified) ?? reason;

    private static string WithoutSourcePrefix(RatingWriteSource source, string detail)
    {
        string name = source.DisplayName;
        if (detail.StartsWith(name + "：", StringComparison.Ordinal)
            || detail.StartsWith(name + " ", StringComparison.Ordinal)
            || detail.StartsWith(name + "\u2009", StringComparison.Ordinal))
        {
            return detail[(name.Length + 1)..].TrimStart();
        }

        if (detail.StartsWith(name, StringComparison.Ordinal) && detail.Length > name.Length)
        {
            char next = detail[name.Length];
            if (next >= '\u4E00' && next <= '\u9FFF')
                return detail[name.Length..];
        }

        return detail;
    }

    /// <summary>容器不支持或无 canonical XMP 包/只读能力缺失：可安全回退为仅写数据库。</summary>
    private static bool IsUnsupportedFailure(Exception exception) =>
        exception is StorageException
        {
            Error: StorageError.Unsupported or StorageError.NotSeekable,
        } or NotSupportedException;

    /// <summary>仅文件格式/容器能力不支持可回退写库；已有 sidecar 异常、包损坏与多候选冲突不得回退跳过。</summary>
    private static bool IsUnsupportedOnlyCandidate(RatingWriteSource source, Exception exception)
    {
        if (source.Kind == XmpRatingSource.Sidecar) return false;
        if (!IsUnsupportedFailure(exception)) return false;
        string detail = exception.Message;
        return !detail.Contains(Strings.Reason.TiffInvalid, StringComparison.Ordinal) &&
               !detail.Contains(Strings.Reason.TiffDirectoryDamaged, StringComparison.Ordinal) &&
               !detail.Contains(Strings.Reason.TiffXmpInvalid, StringComparison.Ordinal) &&
               !detail.Contains(Strings.Reason.HeifMultipleMetadata, StringComparison.Ordinal) &&
               !detail.Contains(Strings.Reason.HeifStructureDamaged, StringComparison.Ordinal) &&
               !detail.Contains(Strings.Reason.XmpInvalid, StringComparison.Ordinal) &&
               !detail.Contains(Strings.Reason.XmpConflictInFile, StringComparison.Ordinal) &&
               !detail.Contains(Strings.Reason.XmpMultiplePackets, StringComparison.Ordinal) &&
               !detail.Contains(Strings.Reason.XmpExtendedUnsupported, StringComparison.Ordinal) &&
               !detail.Contains(Strings.Reason.XmpEmpty, StringComparison.Ordinal);
    }

    private static StorageException WrapFailure(Exception exception) =>
        exception is StorageException storage
            ? storage
            : new StorageException(
                StorageError.IoError,
                Strings.Reason.XmpWriteFailed(Platform.StatusMessages.ReasonFor(exception)),
                exception);

    private static bool IsStale(GroupGate gate, long sequence) =>
        sequence != Volatile.Read(ref gate.LatestSequence);

    private static async Task<byte[]> ReadAllBytesAsync(
        IFileRef file,
        CancellationToken cancellationToken)
    {
        await using var stream = await file.OpenReadAsync(cancellationToken).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer, cancellationToken).ConfigureAwait(false);
        return buffer.ToArray();
    }

    private static async Task<byte[]?> TryReadAllBytesAsync(IFileRef file)
    {
        try
        {
            var properties = await file.GetBasicPropertiesAsync(CancellationToken.None).ConfigureAwait(false);
            if (!properties.Exists) return null;
            return await ReadAllBytesAsync(file, CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            return null;
        }
    }

    private static async Task<StorageRevision?> TryGetRevisionAsync(IFileRef file)
    {
        try
        {
            var properties = await file.GetBasicPropertiesAsync(CancellationToken.None).ConfigureAwait(false);
            return properties.Exists ? properties.Revision : null;
        }
        catch
        {
            return null;
        }
    }

    private static async Task<IFileRef?> TryFindFileAsync(IFolderRef folder, string name)
    {
        try
        {
            return await folder.FindFileAsync(name, CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            return null;
        }
    }

    private static XmpRatingSnapshot TryParseSnapshot(byte[] bytes, XmpRatingSource source)
    {
        try
        {
            return XmpRatingReader.ReadPacket(bytes, source);
        }
        catch
        {
            return new XmpRatingSnapshot(
                XmpRatingState.Invalid, null, source, Strings.Reason.XmpInvalid);
        }
    }

    private (GroupGate Gate, long Sequence) Register(string groupId)
    {
        lock (_registryLock)
        {
            if (!_gates.TryGetValue(groupId, out var gate))
            {
                gate = new GroupGate();
                _gates[groupId] = gate;
            }

            gate.References++;
            var sequence = Interlocked.Increment(ref _sequence);
            Volatile.Write(ref gate.LatestSequence, sequence);
            return (gate, sequence);
        }
    }

    private void Unregister(string groupId, GroupGate gate)
    {
        lock (_registryLock)
        {
            gate.References--;
            if (gate.References <= 0 &&
                _gates.TryGetValue(groupId, out var current) &&
                ReferenceEquals(current, gate))
            {
                _gates.Remove(groupId);
            }
        }
    }

    private sealed record SourceCollection(
        List<RatingWriteSource> Sources,
        Dictionary<StorageItemId, List<RatingWriteSource>> Owners,
        StorageItemId? ExpectedSidecarId,
        string? ExpectedSidecarName,
        IFolderRef? ExpectedSidecarFolder);

    private enum WriteKind
    {
        InPlace,
        SidecarReplace,
        SidecarCreate,
    }

    /// <summary>组内唯一的一个物理写入目标（内嵌包或共享 sidecar）。</summary>
    private sealed class RatingWriteSource(
        ImageFile owner,
        IFileRef target,
        XmpRatingSource kind,
        IXmpRatingStore? store)
    {
        public ImageFile Owner { get; } = owner;

        public IFileRef Target { get; set; } = target;

        public XmpRatingSource Kind { get; } = kind;

        public IXmpRatingStore? Store { get; } = store;

        public string DisplayName => Target.Name;
    }

    private sealed class PlannedWrite
    {
        private PlannedWrite(RatingWriteSource source, WriteKind kind, XmpRatingSnapshot beforeSnapshot)
        {
            Source = source;
            Kind = kind;
            BeforeSnapshot = beforeSnapshot;
        }

        public RatingWriteSource Source { get; }

        public WriteKind Kind { get; }

        public XmpRatingSnapshot BeforeSnapshot { get; }

        public bool NoChange { get; private init; }

        public XmpRatingPreparation? Preparation { get; private init; }

        public StorageRevision? BeforeRevision { get; private init; }

        public byte[]? OriginalPacket { get; private init; }

        public byte[]? UpdatedPacket { get; private init; }

        public IFolderRef? CreateFolder { get; private init; }

        public string? CreateName { get; private init; }

        public StorageItemId? ExpectedSidecarId { get; private init; }

        public byte[]? CreateBytes { get; private init; }

        public int Rating { get; private init; }

        public static PlannedWrite InPlace(
            RatingWriteSource source,
            XmpRatingPreparation preparation,
            XmpRatingSnapshot beforeSnapshot) => new(source, WriteKind.InPlace, beforeSnapshot)
        {
            NoChange = preparation.NoChange,
            Preparation = preparation,
            BeforeRevision = preparation.Revision,
            Rating = preparation.Rating,
        };

        public static PlannedWrite ReplaceSidecar(
            RatingWriteSource source,
            StorageRevision? beforeRevision,
            byte[] originalPacket,
            byte[] updatedPacket,
            XmpRatingSnapshot beforeSnapshot,
            int rating) => new(source, WriteKind.SidecarReplace, beforeSnapshot)
        {
            BeforeRevision = beforeRevision,
            OriginalPacket = originalPacket,
            UpdatedPacket = updatedPacket,
            Rating = rating,
        };

        public static PlannedWrite CreateSidecar(
            RatingWriteSource source,
            IFolderRef folder,
            string name,
            StorageItemId expectedId,
            byte[] bytes,
            XmpRatingSnapshot beforeSnapshot,
            int rating) => new(source, WriteKind.SidecarCreate, beforeSnapshot)
        {
            CreateFolder = folder,
            CreateName = name,
            ExpectedSidecarId = expectedId,
            CreateBytes = bytes,
            Rating = rating,
        };
    }

    private sealed class CommitReceipt(PlannedWrite plan)
    {
        public PlannedWrite Plan { get; } = plan;

        public XmpRatingWriteReceipt? InPlaceReceipt { get; init; }

        public StorageRevision? AfterRevision { get; init; }

        public XmpRatingSnapshot? AfterSnapshot { get; init; }

        public byte[]? WrittenPacket { get; init; }

        public string? Failure { get; init; }
    }

    /// <summary>写入后整组校验的结果：<see cref="Problems"/> 非空即不能按成功收尾。</summary>
    private sealed record RatingVerification(
        IReadOnlyList<string> Problems,
        PlannedWrite? FailedPlan,
        IReadOnlyDictionary<StorageItemId, IReadOnlyList<RatingSourceState>>? VerifiedSources = null,
        bool SourceSetChanged = false,
        bool ExternalRevisionMismatch = false,
        IReadOnlyList<StorageItemId>? ExternallyChangedFiles = null);

    private sealed class GroupGate
    {
        public SemaphoreSlim Semaphore { get; } = new(1, 1);

        public long LatestSequence;

        public int References;
    }
}
