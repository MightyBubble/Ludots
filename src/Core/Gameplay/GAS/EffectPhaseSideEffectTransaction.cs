using System;
using Arch.Buffer;
using Arch.Core;
using Ludots.Core.Components;
using Ludots.Core.Gameplay.GAS.Components;
using Ludots.Core.Gameplay.GAS.Presentation;
using Ludots.Core.Gameplay.Spawning;
using Ludots.Core.Mathematics.FixedPoint;

namespace Ludots.Core.Gameplay.GAS;

/// <summary>
/// Fixed-capacity staging boundary for side effects produced while a persistent
/// effect executes application or lifetime phases. Nothing reaches the world
/// or externally visible queues until every phase has completed successfully.
/// </summary>
public sealed class EffectPhaseSideEffectTransaction : IDisposable
{
    private const int InitialLaneCapacity = 64;

    public const string CapacityExceededError = "GAS.EFFECT_TRANSACTION.ERR.CapacityExceeded";
    public const string ScopeAlreadyActiveError = "GAS.EFFECT_TRANSACTION.ERR.ScopeAlreadyActive";
    public const string ScopeNotActiveError = "GAS.EFFECT_TRANSACTION.ERR.ScopeNotActive";
    public const string UnsupportedSideEffectError = "GAS.EFFECT_TRANSACTION.ERR.UnsupportedSideEffect";
    public const string AttributeTargetInvalidError = "GAS.EFFECT_TRANSACTION.ERR.AttributeTargetInvalid";
    public const string RelationTargetInvalidError = "GAS.EFFECT_TRANSACTION.ERR.RelationTargetInvalid";
    public const string MissingPresentationEventBufferError = "GAS.GRAPH.ERR.MissingGasPresentationEventBuffer";

    private RelationshipLinkSideEffectJournal? _relationshipLinks;

    private readonly World _world;
    private readonly TagOps? _tagOps;
    private readonly EffectRequestQueue? _effectRequests;
    private readonly RuntimeEntitySpawnQueue? _spawnRequests;
    private readonly GasPresentationEventBuffer? _presentationEvents;
    private readonly RootBudgetTable? _rootBudget;
    private readonly int _maxAttributeEntityCapacity;
    private readonly int _maxDirtyEntityCapacity;
    private readonly int _maxEffectRequestCapacity;
    private readonly int _maxSpawnRequestCapacity;
    private readonly int _maxPresentationEventCapacity;
    private readonly int _maxGameplayEventCapacity;
    private readonly int _maxListenerEntityCapacity;
    private readonly int _maxRelationParentCapacity;

    /// <summary>提交取消标记后强制快道效果下一 slice 出桶；由持有系统注入，未注入时取消仅靠自然到期观察。</summary>
    internal Systems.EffectDueWheel? DueWheel { get; set; }
    private Entity[] _attributeEntities = Array.Empty<Entity>();
    private TransactionEntityIndex? _attributeIndex;
    private AttributeBuffer[] _attributeOriginalValues = Array.Empty<AttributeBuffer>();
    private AttributeBuffer[] _attributeValues = Array.Empty<AttributeBuffer>();
    private ulong[] _attributeChangedMasks = Array.Empty<ulong>();
    private GameplayAttributeChangedBits[] _attributeChangedOriginalValues = Array.Empty<GameplayAttributeChangedBits>();
    private float[]?[] _highOriginalBase = Array.Empty<float[]?>();
    private float[]?[] _highOriginalCap = Array.Empty<float[]?>();
    private float[]?[] _highOriginalCurrent = Array.Empty<float[]?>();
    private float[]?[] _highStagedCurrent = Array.Empty<float[]?>();
    private readonly System.Collections.Generic.List<(int Index, int Slot, float Value)> _highStagedOps = new();

    private GameplayAttributeChangedBits[] _attributeChangedValues = Array.Empty<GameplayAttributeChangedBits>();
    private bool[] _attributeChangedExisted = Array.Empty<bool>();
    private Entity[] _dirtyEntities = Array.Empty<Entity>();
    private TransactionEntityIndex? _dirtyIndex;
    private DirtyFlags[] _dirtyOriginalValues = Array.Empty<DirtyFlags>();
    private EffectRequest[] _stagedEffectRequests = Array.Empty<EffectRequest>();
    private RuntimeEntitySpawnRequest[] _stagedSpawnRequests = Array.Empty<RuntimeEntitySpawnRequest>();
    private GasPresentationEvent[] _stagedPresentationEvents = Array.Empty<GasPresentationEvent>();
    private GameplayEvent[] _stagedGameplayEvents = Array.Empty<GameplayEvent>();
    private Entity[] _gameplayEffectEntities = Array.Empty<Entity>();
    private TransactionEntityIndex? _gameplayEffectIndex;
    private GameplayEffect[] _gameplayEffectOriginalValues = Array.Empty<GameplayEffect>();
    private GameplayEffect[] _gameplayEffectValues = Array.Empty<GameplayEffect>();
    private Entity[] _tagEntities = Array.Empty<Entity>();
    private TransactionEntityIndex? _tagIndex;
    private GameplayTagContainer[] _tagOriginalValues = Array.Empty<GameplayTagContainer>();
    private GameplayTagContainer[] _tagValues = Array.Empty<GameplayTagContainer>();
    private TagCountContainer[] _tagCountOriginalValues = Array.Empty<TagCountContainer>();
    private TagCountContainer[] _tagCountValues = Array.Empty<TagCountContainer>();
    private DirtyFlags[] _tagDirtyOriginalValues = Array.Empty<DirtyFlags>();
    private DirtyFlags[] _tagDirtyValues = Array.Empty<DirtyFlags>();
    private Entity[] _activeEffectEntities = Array.Empty<Entity>();
    private TransactionEntityIndex? _activeEffectIndex;
    private ActiveEffectContainer[] _activeEffectOriginalValues = Array.Empty<ActiveEffectContainer>();
    private ActiveEffectContainer[] _activeEffectValues = Array.Empty<ActiveEffectContainer>();
    private Entity[] _destroyedEffects = Array.Empty<Entity>();
    private TransactionEntityIndex? _destroyedEffectIndex;
    private Entity[] _blackboardFloatEntities = Array.Empty<Entity>();
    private TransactionEntityIndex? _blackboardFloatIndex;
    private BlackboardFloatBuffer[] _blackboardFloatOriginalValues = Array.Empty<BlackboardFloatBuffer>();
    private BlackboardFloatBuffer[] _blackboardFloatValues = Array.Empty<BlackboardFloatBuffer>();
    private Entity[] _blackboardIntEntities = Array.Empty<Entity>();
    private TransactionEntityIndex? _blackboardIntIndex;
    private BlackboardIntBuffer[] _blackboardIntOriginalValues = Array.Empty<BlackboardIntBuffer>();
    private BlackboardIntBuffer[] _blackboardIntValues = Array.Empty<BlackboardIntBuffer>();
    private Entity[] _blackboardEntityEntities = Array.Empty<Entity>();
    private TransactionEntityIndex? _blackboardEntityIndex;
    private BlackboardEntityBuffer[] _blackboardEntityOriginalValues = Array.Empty<BlackboardEntityBuffer>();
    private BlackboardEntityBuffer[] _blackboardEntityValues = Array.Empty<BlackboardEntityBuffer>();
    private Entity[] _cancelledEffects = Array.Empty<Entity>();
    private TransactionEntityIndex? _cancelledEffectIndex;
    private bool[] _cancelledEffectOriginalValues = Array.Empty<bool>();
    private Entity[] _aggregateDirtyEntities = Array.Empty<Entity>();
    private TransactionEntityIndex? _aggregateDirtyIndex;
    private bool[] _aggregateDirtyExisted = Array.Empty<bool>();
    private ListenerRegistration[] _listenerRegistrations = Array.Empty<ListenerRegistration>();
    private ListenerRemoval[] _listenerRemovals = Array.Empty<ListenerRemoval>();
    private Entity[] _listenerEntities = Array.Empty<Entity>();
    private TransactionEntityIndex? _listenerIndex;
    private TransactionEntityIndex? _listenerRegistrationCounts;
    private int _listenerRegistrationCountsCapacity;
    private TransactionEntityOwnerIndex? _listenerRemovalIndex;
    private EffectPhaseListenerBuffer[] _listenerOriginalValues = Array.Empty<EffectPhaseListenerBuffer>();
    private EffectPhaseListenerBuffer[] _listenerValues = Array.Empty<EffectPhaseListenerBuffer>();
    private bool[] _listenerExisted = Array.Empty<bool>();
    private Entity[] _relationParentEntities = Array.Empty<Entity>();
    private TransactionEntityIndex? _relationParentIndex;
    private ChildrenBuffer[] _relationParentOriginalValues = Array.Empty<ChildrenBuffer>();
    private ChildrenBuffer[] _relationParentValues = Array.Empty<ChildrenBuffer>();
    private bool[] _relationParentExisted = Array.Empty<bool>();
    private bool[] _relationParentShouldExist = Array.Empty<bool>();
    private Entity[] _relationChildEntities = Array.Empty<Entity>();
    private TransactionEntityIndex? _relationChildIndex;
    private ChildOf[] _relationChildOriginalValues = Array.Empty<ChildOf>();
    private ChildOf[] _relationChildValues = Array.Empty<ChildOf>();
    private bool[] _relationChildExisted = Array.Empty<bool>();
    private bool[] _relationSnapPositions = Array.Empty<bool>();
    private WorldPositionCm[] _relationWorldPositionOriginalValues = Array.Empty<WorldPositionCm>();
    private WorldPositionCm[] _relationWorldPositionValues = Array.Empty<WorldPositionCm>();
    private bool[] _relationWorldPositionExisted = Array.Empty<bool>();
    private PreviousWorldPositionCm[] _relationPreviousPositionOriginalValues = Array.Empty<PreviousWorldPositionCm>();
    private PreviousWorldPositionCm[] _relationPreviousPositionValues = Array.Empty<PreviousWorldPositionCm>();
    private bool[] _relationPreviousPositionExisted = Array.Empty<bool>();
    private Entity[] _relationSnapSourceEntities = Array.Empty<Entity>();
    private WorldPositionCm[] _relationSnapSourceWorldPositionOriginalValues = Array.Empty<WorldPositionCm>();
    private bool[] _relationSnapSourceWorldPositionExisted = Array.Empty<bool>();
    private PreviousWorldPositionCm[] _relationSnapSourcePreviousPositionOriginalValues = Array.Empty<PreviousWorldPositionCm>();
    private bool[] _relationSnapSourcePreviousPositionExisted = Array.Empty<bool>();
    private Ludots.Core.Components.AttachedLocalPose[] _relationAttachedOriginalValues = Array.Empty<Ludots.Core.Components.AttachedLocalPose>();
    private Ludots.Core.Components.AttachedLocalPose[] _relationAttachedValues = Array.Empty<Ludots.Core.Components.AttachedLocalPose>();
    private bool[] _relationAttachedOriginalExisted = Array.Empty<bool>();
    private bool[] _relationAttachedStaged = Array.Empty<bool>();
    private bool[] _relationDetachRequested = Array.Empty<bool>();
    private byte[] _relationDetachPlacement = Array.Empty<byte>();
    private int[] _relationDetachRadiusCm = Array.Empty<int>();
    private bool[] _relationFacingWrite = Array.Empty<bool>();
    private FacingDirection[] _relationFacingValues = Array.Empty<FacingDirection>();
    private bool[] _relationFacingOriginalExisted = Array.Empty<bool>();
    private FacingDirection[] _relationFacingOriginalValues = Array.Empty<FacingDirection>();
    private bool[] _relationAuthorityPendingAttached = Array.Empty<bool>();
    private bool[] _relationAuthorityPendingHandback = Array.Empty<bool>();
    private byte[] _relationNavMembershipOps = Array.Empty<byte>();
    private Ludots.Core.MassNavigation.Runtime.MassNavigationAgent[] _relationNavAgentValues = Array.Empty<Ludots.Core.MassNavigation.Runtime.MassNavigationAgent>();
    private bool[] _relationNavAgentOriginalExisted = Array.Empty<bool>();
    private Ludots.Core.MassNavigation.Runtime.MassNavigationAgent[] _relationNavAgentOriginalValues = Array.Empty<Ludots.Core.MassNavigation.Runtime.MassNavigationAgent>();
    private bool[] _relationNavAgentIndexOriginalExisted = Array.Empty<bool>();
    private Ludots.Core.MassNavigation.Runtime.MassNavigationAgentIndex[] _relationNavAgentIndexOriginalValues = Array.Empty<Ludots.Core.MassNavigation.Runtime.MassNavigationAgentIndex>();
    private bool[] _relationNavAgentProfileOriginalExisted = Array.Empty<bool>();
    private Ludots.Core.MassNavigation.Runtime.MassNavigationAgentProfile[] _relationNavAgentProfileOriginalValues = Array.Empty<Ludots.Core.MassNavigation.Runtime.MassNavigationAgentProfile>();
    private bool[] _relationSuspendedNavOriginalExisted = Array.Empty<bool>();
    private Ludots.Core.MassNavigation.Runtime.SuspendedNavMembership[] _relationSuspendedNavOriginalValues = Array.Empty<Ludots.Core.MassNavigation.Runtime.SuspendedNavMembership>();
    private int[] _relationParentRingTotal = Array.Empty<int>();
    private ushort[] _relationParentRingSlotsTaken = Array.Empty<ushort>();
    private readonly Ludots.Core.Movement.PoseAuthorityArbiter? _poseAuthorityArbiter;
    private readonly AttributeAggregateDirtyRegistry? _aggregateDirty;
    private CommandBuffer? _structuralCommands;
    private CommandBuffer? _structuralRollbackCommands;
    private readonly int _structuralCommandCapacity;
    private int _attributeCount;
    private int _dirtyEntityCount;
    private int _effectRequestCount;
    private int _spawnRequestCount;
    private int _presentationEventCount;
    private int _gameplayEventCount;
    private int _gameplayEffectCount;
    private int _tagEntityCount;
    private int _activeEffectCount;
    private int _destroyedEffectCount;
    private int _blackboardFloatCount;
    private int _blackboardIntCount;
    private int _blackboardEntityCount;
    private int _cancelledEffectCount;
    private int _aggregateDirtyCount;
    private int _listenerRegistrationCount;
    private int _listenerRemovalCount;
    private int _listenerEntityCount;
    private int _relationParentCount;
    private int _relationChildCount;
    private GameplayEventBus? _gameplayEventBus;
    private bool _worldCommitStarted;
    private bool _externalCommitStarted;
    private DirtyEntityQueue.WriteCheckpoint _dirtyEntityCheckpoint;
    private EffectRequestQueue.WriteCheckpoint _effectRequestCheckpoint;
    private RuntimeEntitySpawnQueue.WriteCheckpoint _spawnRequestCheckpoint;
    private int _presentationEventCheckpoint;
    private GameplayEventBus.WriteCheckpoint _gameplayEventCheckpoint;
    private RootBudgetTable.WriteCheckpoint _rootBudgetCheckpoint;

    public EffectPhaseSideEffectTransaction(
        World world,
        TagOps? tagOps,
        EffectRequestQueue? effectRequests,
        RuntimeEntitySpawnQueue? spawnRequests,
        GasPresentationEventBuffer? presentationEvents,
        int attributeEntityCapacity,
        RootBudgetTable? rootBudget = null,
        Ludots.Core.Movement.PoseAuthorityArbiter? poseAuthorityArbiter = null,
        AttributeAggregateDirtyRegistry? aggregateDirty = null)
    {
        if (attributeEntityCapacity <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(attributeEntityCapacity));
        }

        _world = world ?? throw new ArgumentNullException(nameof(world));
        _tagOps = tagOps;
        _aggregateDirty = aggregateDirty;
        _effectRequests = effectRequests;
        _spawnRequests = spawnRequests;
        _presentationEvents = presentationEvents;
        _rootBudget = rootBudget;
        _maxAttributeEntityCapacity = attributeEntityCapacity;
        _maxDirtyEntityCapacity = checked(attributeEntityCapacity + 1);
        _maxEffectRequestCapacity = effectRequests?.TotalCapacity ?? 1;
        _maxSpawnRequestCapacity = spawnRequests?.Capacity ?? 1;
        _maxPresentationEventCapacity = presentationEvents?.Capacity ?? 1;
        _maxGameplayEventCapacity = GasConstants.MAX_GAMEPLAY_EVENTS_PER_FRAME;
        _maxListenerEntityCapacity = checked(attributeEntityCapacity * 2);
        _maxRelationParentCapacity = checked(attributeEntityCapacity * 2);
        _poseAuthorityArbiter = poseAuthorityArbiter;
        _structuralCommandCapacity = Math.Min(InitialLaneCapacity, checked(attributeEntityCapacity * 16));
    }

    public bool IsActive { get; private set; }

    public void Begin()
    {
        if (IsActive)
        {
            throw new InvalidOperationException(ScopeAlreadyActiveError);
        }

        ClearIndexes();
        _attributeCount = 0;
        _dirtyEntityCount = 0;
        _effectRequestCount = 0;
        _spawnRequestCount = 0;
        _presentationEventCount = 0;
        _gameplayEventCount = 0;
        _gameplayEffectCount = 0;
        _tagEntityCount = 0;
        _activeEffectCount = 0;
        _destroyedEffectCount = 0;
        _blackboardFloatCount = 0;
        _blackboardIntCount = 0;
        _blackboardEntityCount = 0;
        _cancelledEffectCount = 0;
        _aggregateDirtyCount = 0;
        _listenerRegistrationCount = 0;
        _listenerRemovalCount = 0;
        _listenerEntityCount = 0;
        _relationParentCount = 0;
        _relationChildCount = 0;
        _relationshipLinks?.Clear();
        _gameplayEventBus = null;
        _worldCommitStarted = false;
        _externalCommitStarted = false;
        if (_rootBudget != null)
        {
            _rootBudgetCheckpoint = _rootBudget.CaptureWriteCheckpoint();
        }
        IsActive = true;
    }

    public bool HasPendingRelationshipLinks => _relationshipLinks != null && _relationshipLinks.HasPending;

    internal void ApplyStagedRelationshipLinks()
    {
        RequireActive();
        _relationshipLinks?.Commit();
    }

    public void StageRelationshipEnsureLink(Ludots.Core.Gameplay.Relationships.RelationshipRuntime runtime, Entity source, Entity target, int typeId)
    {
        RequireActive();
        EnsureRelationshipLinks().StageEnsure(runtime, source, target, typeId);
    }

    public void StageRelationshipRemoveLink(Ludots.Core.Gameplay.Relationships.RelationshipRuntime runtime, Entity source, Entity target, int typeId)
    {
        RequireActive();
        EnsureRelationshipLinks().StageRemove(runtime, source, target, typeId);
    }

    public short StageRelationshipSetMetric(Ludots.Core.Gameplay.Relationships.RelationshipRuntime runtime, Entity source, Entity target, int typeId, int metricId, int value)
    {
        RequireActive();
        return EnsureRelationshipLinks().StageSetMetric(runtime, source, target, typeId, metricId, value);
    }

    public short StageRelationshipAddMetric(Ludots.Core.Gameplay.Relationships.RelationshipRuntime runtime, Entity source, Entity target, int typeId, int metricId, int delta)
    {
        RequireActive();
        return EnsureRelationshipLinks().StageAddMetric(runtime, source, target, typeId, metricId, delta);
    }

    public void StageRelationshipSetFlag(Ludots.Core.Gameplay.Relationships.RelationshipRuntime runtime, Entity source, Entity target, int typeId, int flagId, bool enabled)
    {
        RequireActive();
        EnsureRelationshipLinks().StageSetFlag(runtime, source, target, typeId, flagId, enabled);
    }

    public bool TryReadRelationshipHasLink(Ludots.Core.Gameplay.Relationships.RelationshipRuntime runtime, Entity source, Entity target, int typeId, out bool hasLink)
    {
        if (_relationshipLinks == null)
        {
            hasLink = false;
            return false;
        }

        return _relationshipLinks.TryReadHasLink(runtime, source, target, typeId, out hasLink);
    }

    public bool TryReadRelationshipMetric(Ludots.Core.Gameplay.Relationships.RelationshipRuntime runtime, Entity source, Entity target, int metricId, int typeId, out short value)
    {
        if (_relationshipLinks == null)
        {
            value = 0;
            return false;
        }

        return _relationshipLinks.TryReadMetric(runtime, source, target, metricId, typeId, out value);
    }

    public bool TryReadRelationshipFlag(Ludots.Core.Gameplay.Relationships.RelationshipRuntime runtime, Entity source, Entity target, int flagId, int typeId, out bool enabled)
    {
        if (_relationshipLinks == null)
        {
            enabled = false;
            return false;
        }

        return _relationshipLinks.TryReadFlag(runtime, source, target, flagId, typeId, out enabled);
    }

    public void AdjustRelationshipOutgoing(Ludots.Core.Gameplay.Relationships.RelationshipRuntime runtime, Entity source, int typeId, Span<Entity> buffer, ref int count, ref int dropped)
    {
        _relationshipLinks?.AdjustOutgoing(runtime, source, typeId, buffer, ref count, ref dropped);
    }

    public void AdjustRelationshipIncoming(Ludots.Core.Gameplay.Relationships.RelationshipRuntime runtime, Entity target, int typeId, Span<Entity> buffer, ref int count, ref int dropped)
    {
        _relationshipLinks?.AdjustIncoming(runtime, target, typeId, buffer, ref count, ref dropped);
    }

    public void RebuildRelationshipBetweenPair(Ludots.Core.Gameplay.Relationships.RelationshipRuntime runtime, Entity source, Entity target, int typeId, Span<Entity> buffer, out int count, out int dropped)
        => EnsureRelationshipLinks().RebuildBetweenPair(runtime, source, target, typeId, buffer, out count, out dropped);

    public void KeepRelationshipMutual(Ludots.Core.Gameplay.Relationships.RelationshipRuntime runtime, Entity second, int typeId, Span<Entity> buffer, ref int count)
        => EnsureRelationshipLinks().KeepMutual(runtime, second, typeId, buffer, ref count);

    public void StageSetParent(Entity subject, Entity parent, bool snapSubjectToParentPosition)
    {
        RequireActive();
        if (!_world.IsAlive(subject) || !_world.IsAlive(parent) || subject == parent)
        {
            throw new InvalidOperationException(
                $"{RelationTargetInvalidError}: subject={subject.Id}, parent={parent.Id}.");
        }
        WorldPositionCm parentPosition = default;
        if (snapSubjectToParentPosition && !TryReadRelationWorldPosition(parent, out parentPosition))
        {
            throw new InvalidOperationException(
                $"GAS.EFFECT_TRANSACTION.ERR.RelationParentPositionMissing: entity={parent.Id}.");
        }

        int childIndex = GetOrAddRelationChild(subject);
        Entity currentParent = _relationChildValues[childIndex].Parent;
        int newParentIndex = GetOrAddRelationParent(parent);
        bool alreadyContained = _relationParentValues[newParentIndex].Contains(in subject);
        if (!alreadyContained && _relationParentValues[newParentIndex].Count >= GasConstants.MAX_CHILDREN_BUFFER_CAPACITY)
        {
            throw new InvalidOperationException(
                $"{CapacityExceededError}: destination=ChildrenBuffer, entity={parent.Id}, capacity={GasConstants.MAX_CHILDREN_BUFFER_CAPACITY}.");
        }

        int oldParentIndex = -1;
        if (currentParent != Entity.Null && currentParent != parent && _world.IsAlive(currentParent))
        {
            oldParentIndex = GetOrAddRelationParent(currentParent);
        }

        if (oldParentIndex >= 0)
        {
            _relationParentValues[oldParentIndex].Remove(in subject);
        }
        if (!alreadyContained && !_relationParentValues[newParentIndex].Add(in subject))
        {
            throw new InvalidOperationException("GAS.EFFECT_TRANSACTION.ERR.ValidatedRelationCommitFailed");
        }

        _relationParentShouldExist[newParentIndex] = true;
        _relationChildValues[childIndex] = new ChildOf { Parent = parent };
        if (!snapSubjectToParentPosition)
        {
            return;
        }

        WorldPositionCm stagedParentPosition = parentPosition;
        PreviousWorldPositionCm stagedPreviousPosition =
            TryReadRelationPreviousPosition(parent, out PreviousWorldPositionCm parentPreviousPosition)
                ? parentPreviousPosition
                : new PreviousWorldPositionCm { Value = stagedParentPosition.Value };
        _relationSnapPositions[childIndex] = true;
        _relationWorldPositionValues[childIndex] = stagedParentPosition;
        _relationPreviousPositionValues[childIndex] = stagedPreviousPosition;
        CaptureRelationSnapSource(childIndex, parent);
    }

    /// <summary>
    /// Stage attachment 绑定（AttachOp 事务路径）：ChildOf + AttachedLocalPose + 初始派生位姿 +
    /// Attached 写权授予。写权切换经仲裁器 pending 在下一固定步边界结算；事务回滚撤销 pending。
    /// detach 与 attach 可在同一事务内交错（后 stage 者生效，写权待办相应抵消）。
    /// </summary>
    public void StageAttach(
        Entity subject,
        Entity parent,
        in Ludots.Core.Components.AttachedLocalPose localPose)
    {
        RequireActive();
        if (!_world.IsAlive(subject) || !_world.IsAlive(parent) || subject == parent)
        {
            throw new InvalidOperationException(
                $"{Ludots.Core.Gameplay.Attachment.AttachmentOps.TargetInvalidError}: subject={subject.Id}, parent={parent.Id}.");
        }

        int childIndex = GetOrAddRelationChild(subject);
        ThrowIfStagedRelationCycle(subject, parent);
        WorldPositionCm parentPosition;
        if (!TryReadRelationWorldPosition(parent, out parentPosition))
        {
            throw new InvalidOperationException(
                $"{Ludots.Core.Gameplay.Attachment.AttachmentOps.ParentPositionMissingError}: parent={parent.Id}.");
        }

        StageNavMembershipSuspend(childIndex, subject);
        StageAttachedAuthorityGrant(childIndex, subject);

        Entity currentParent = _relationChildValues[childIndex].Parent;
        int newParentIndex = GetOrAddRelationParent(parent);
        bool alreadyContained = _relationParentValues[newParentIndex].Contains(in subject);
        if (!alreadyContained && _relationParentValues[newParentIndex].Count >= GasConstants.MAX_CHILDREN_BUFFER_CAPACITY)
        {
            throw new InvalidOperationException(
                $"{CapacityExceededError}: destination=ChildrenBuffer, entity={parent.Id}, capacity={GasConstants.MAX_CHILDREN_BUFFER_CAPACITY}.");
        }

        int oldParentIndex = -1;
        if (currentParent != Entity.Null && currentParent != parent && _world.IsAlive(currentParent))
        {
            oldParentIndex = GetOrAddRelationParent(currentParent);
        }

        if (oldParentIndex >= 0)
        {
            _relationParentValues[oldParentIndex].Remove(in subject);
        }
        if (!alreadyContained && !_relationParentValues[newParentIndex].Add(in subject))
        {
            throw new InvalidOperationException("GAS.EFFECT_TRANSACTION.ERR.ValidatedRelationCommitFailed");
        }

        _relationParentShouldExist[newParentIndex] = true;
        _relationChildValues[childIndex] = new ChildOf { Parent = parent };
        _relationDetachRequested[childIndex] = false;
        _relationAttachedStaged[childIndex] = true;
        _relationAttachedValues[childIndex] = localPose;

        TryReadRelationFacing(parent, out float parentFacing);
        bool subjectHasFacing = TryReadRelationFacing(subject, out float subjectFacing);
        float ownFacing = Ludots.Core.Gameplay.Attachment.AttachedPoseMath.ResolveOwnFacingRad(
            subjectHasFacing,
            subjectFacing,
            parentFacing);
        Fix64Vec2 worldPosition = Ludots.Core.Gameplay.Attachment.AttachedPoseMath.ComposeWorldPosition(
            in parentPosition.Value,
            parentFacing,
            ownFacing,
            in localPose);
        _relationSnapPositions[childIndex] = true;
        _relationWorldPositionValues[childIndex] = new WorldPositionCm { Value = worldPosition };
        _relationPreviousPositionValues[childIndex] = new PreviousWorldPositionCm { Value = worldPosition };
        CaptureRelationSnapSource(childIndex, parent);

        if (localPose.InheritParentFacing != 0)
        {
            if (!_world.Has<FacingDirection>(parent))
            {
                throw new InvalidOperationException(
                    $"{Ludots.Core.Gameplay.Attachment.AttachmentOps.ParentPositionMissingError}: parent={parent.Id}, reason=inherit-facing-without-parent-facing.");
            }

            _relationFacingWrite[childIndex] = true;
            _relationFacingValues[childIndex] = new FacingDirection
            {
                AngleRad = parentFacing + localPose.LocalFacingRad.ToFloat(),
            };
        }
        else if (!_relationFacingOriginalExisted[childIndex] && localPose.LocalFacingRad != Fix64.Zero)
        {
            _relationFacingWrite[childIndex] = true;
            _relationFacingValues[childIndex] = new FacingDirection
            {
                AngleRad = localPose.LocalFacingRad.ToFloat(),
            };
        }
    }

    /// <summary>
    /// Stage attachment 解除（DetachOp 事务路径）：拆边 + Attached 写权归还 + 按落位参数写终位姿。
    /// 周界环的槽序取子实体在（staged）父 ChildrenBuffer 中的序号，同批多 detach 天然错开。
    /// </summary>
    public void StageDetach(Entity subject, Ludots.Core.Gameplay.Attachment.DetachPlacement placement, int perimeterRadiusCm)
    {
        RequireActive();
        if (!_world.IsAlive(subject))
        {
            throw new InvalidOperationException(
                $"{Ludots.Core.Gameplay.Attachment.AttachmentOps.MissingChildOfError}: subject={subject.Id}.");
        }

        int childIndex = GetOrAddRelationChild(subject);
        Entity parent = _relationChildValues[childIndex].Parent;
        if (_relationDetachRequested[childIndex] || parent == Entity.Null)
        {
            throw new InvalidOperationException(
                $"{Ludots.Core.Gameplay.Attachment.AttachmentOps.MissingChildOfError}: subject={subject.Id}, parent={parent.Id}.");
        }

        int ringSlot = 0;
        int ringSlotCount = 0;
        int parentIndex = -1;
        if (_world.IsAlive(parent))
        {
            parentIndex = GetOrAddRelationParent(parent);
            ChildrenBuffer stagedChildren = _relationParentValues[parentIndex];
            if (Ludots.Core.Gameplay.Attachment.AttachmentOps.FindChildIndex(in stagedChildren, in subject) < 0)
            {
                throw new InvalidOperationException(
                    $"{Ludots.Core.Gameplay.Attachment.AttachmentOps.ParentBufferMissingError}: parent={parent.Id}, subject={subject.Id}.");
            }

            // 周界槽位按父行分配：总槽数定格于该父本事务内第一次 detach 时的子数，
            // 槽位用位图取首个空位——同事务批量 detach 天然错开，不受缓冲收缩影响。
            if (_relationParentRingTotal[parentIndex] == 0)
            {
                _relationParentRingTotal[parentIndex] = stagedChildren.Count;
            }

            ringSlotCount = _relationParentRingTotal[parentIndex];
            if (ringSlotCount > sizeof(ushort) * 8)
            {
                throw new InvalidOperationException(
                    $"{CapacityExceededError}: destination=DetachRingSlots, parent={parent.Id}, count={ringSlotCount}.");
            }

            ushort freeMask = (ushort)(~_relationParentRingSlotsTaken[parentIndex] & ((1 << ringSlotCount) - 1));
            if (freeMask == 0)
            {
                throw new InvalidOperationException(
                    $"{CapacityExceededError}: destination=DetachRingSlots, parent={parent.Id}, all {ringSlotCount} slots taken.");
            }

            ringSlot = System.Numerics.BitOperations.TrailingZeroCount(freeMask);
            _relationParentRingSlotsTaken[parentIndex] |= (ushort)(1 << ringSlot);
        }
        else if (placement == Ludots.Core.Gameplay.Attachment.DetachPlacement.ParentPerimeterRing)
        {
            throw new InvalidOperationException(
                $"{Ludots.Core.Gameplay.Attachment.AttachmentOps.TargetInvalidError}: subject={subject.Id}, parent={parent.Id}, reason=perimeter-requires-live-parent.");
        }

        StageNavMembershipRestore(childIndex, subject);
        StageDetachedAuthorityHandback(childIndex, subject);

        // 同事务 attach→detach：attach 阶段 stage 过的初始位姿写不再落地
        //（净效果是未挂接），除非本 detach 自身声明了落位策略。
        _relationSnapPositions[childIndex] = false;
        if (placement == Ludots.Core.Gameplay.Attachment.DetachPlacement.ParentPerimeterRing)
        {
            if (!TryReadRelationWorldPosition(parent, out WorldPositionCm parentPosition))
            {
                throw new InvalidOperationException(
                    $"{Ludots.Core.Gameplay.Attachment.AttachmentOps.ParentPositionMissingError}: parent={parent.Id}.");
            }

            Fix64Vec2 ringOffset = Ludots.Core.Gameplay.Attachment.AttachedPoseMath.PerimeterRingOffsetCm(
                ringSlot,
                ringSlotCount,
                perimeterRadiusCm);
            Fix64Vec2 ringPosition = parentPosition.Value + ringOffset;
            _relationSnapPositions[childIndex] = true;
            _relationWorldPositionValues[childIndex] = new WorldPositionCm { Value = ringPosition };
            _relationPreviousPositionValues[childIndex] = new PreviousWorldPositionCm { Value = ringPosition };
            CaptureRelationSnapSource(childIndex, parent);
        }

        if (parentIndex >= 0)
        {
            _relationParentValues[parentIndex].Remove(in subject);
        }

        _relationChildValues[childIndex] = default;
        _relationDetachRequested[childIndex] = true;
        _relationDetachPlacement[childIndex] = (byte)placement;
        _relationDetachRadiusCm[childIndex] = perimeterRadiusCm;
        _relationAttachedStaged[childIndex] = false;
        _relationFacingWrite[childIndex] = false;
    }

    /// <summary>Stage 普通拆边（RemoveParent 的事务对称化）：等价于 KeepWorldPose 落位的 detach。</summary>
    public void StageRemoveParent(Entity subject)
    {
        StageDetach(subject, Ludots.Core.Gameplay.Attachment.DetachPlacement.KeepWorldPose, 0);
    }

    private void StageAttachedAuthorityGrant(int childIndex, Entity subject)
    {
        if (_relationAuthorityPendingHandback[childIndex])
        {
            if (_poseAuthorityArbiter == null || !_poseAuthorityArbiter.RemovePendingTransition(subject))
            {
                throw new InvalidOperationException(
                    $"{Ludots.Core.Gameplay.Attachment.AttachmentOps.MissingArbiterError}: subject={subject.Id}, operation=CancelHandbackPending.");
            }

            _relationAuthorityPendingHandback[childIndex] = false;
            return;
        }

        if (_relationAuthorityPendingAttached[childIndex])
        {
            return;
        }

        if (!_world.Has<PoseAuthority>(subject))
        {
            return;
        }

        PoseAuthorityKind current = _world.Get<PoseAuthority>(subject).Value;
        if (current == PoseAuthorityKind.Physics || current == PoseAuthorityKind.Displacement)
        {
            throw new InvalidOperationException(
                $"{Ludots.Core.Gameplay.Attachment.AttachmentOps.AuthorityConflictError}: subject={subject.Id}, current={current}.");
        }

        if (current == PoseAuthorityKind.Nav)
        {
            if (_poseAuthorityArbiter == null)
            {
                throw new InvalidOperationException(
                    $"{Ludots.Core.Gameplay.Attachment.AttachmentOps.MissingArbiterError}: subject={subject.Id}, operation=AttachedGrant.");
            }

            _poseAuthorityArbiter.RequestAttachedAuthority(_world, subject);
            _relationAuthorityPendingAttached[childIndex] = true;
        }
    }

    private void StageDetachedAuthorityHandback(int childIndex, Entity subject)
    {
        if (_relationAuthorityPendingAttached[childIndex])
        {
            if (_poseAuthorityArbiter == null || !_poseAuthorityArbiter.RemovePendingTransition(subject))
            {
                throw new InvalidOperationException(
                    $"{Ludots.Core.Gameplay.Attachment.AttachmentOps.MissingArbiterError}: subject={subject.Id}, operation=CancelAttachedPending.");
            }

            _relationAuthorityPendingAttached[childIndex] = false;
            return;
        }

        if (!_world.Has<PoseAuthority>(subject) ||
            _world.Get<PoseAuthority>(subject).Value != PoseAuthorityKind.Attached)
        {
            return;
        }

        if (_relationAuthorityPendingHandback[childIndex])
        {
            return;
        }

        if (_poseAuthorityArbiter == null)
        {
            throw new InvalidOperationException(
                $"{Ludots.Core.Gameplay.Attachment.AttachmentOps.MissingArbiterError}: subject={subject.Id}, operation=AttachedHandback.");
        }

        _poseAuthorityArbiter.RequestAttachedHandback(_world, subject);
        _relationAuthorityPendingHandback[childIndex] = true;
    }

    /// <summary>环检测走 staged 视图：已 stage 的 ChildOf（含本事务内的 detach）优先于世界态。</summary>
    private void ThrowIfStagedRelationCycle(Entity child, Entity parent)
    {
        Entity current = parent;
        int steps = 0;
        while (current != Entity.Null)
        {
            if (current == child)
            {
                throw new InvalidOperationException(
                    $"{Ludots.Core.Gameplay.Attachment.AttachmentOps.CycleError}: child={child.Id}, parent={parent.Id}.");
            }

            current = FindStagedChildParent(current);
            steps++;
            if (steps > 1024)
            {
                throw new InvalidOperationException(
                    $"{Ludots.Core.Gameplay.Attachment.AttachmentOps.CycleError}: staged walk exceeded 1024 ancestors without reaching a root.");
            }
        }
    }

    private Entity FindStagedChildParent(Entity entity)
    {
        int index = FindIndex(_relationChildIndex, entity);
        if (index >= 0)
        {
            return _relationDetachRequested[index] ? Entity.Null : _relationChildValues[index].Parent;
        }

        return _world.Has<ChildOf>(entity) ? _world.Get<ChildOf>(entity).Parent : Entity.Null;
    }

    public bool TryReadAttributeCurrent(Entity entity, int attributeId, out float value)
    {
        if (TryGetAttributeCurrent(entity, attributeId, out value))
        {
            return true;
        }
        if (_world.IsAlive(entity) && _world.Has<AttributeBuffer>(entity))
        {
            value = _world.Get<AttributeBuffer>(entity).GetCurrent(attributeId);
            return true;
        }

        value = 0f;
        return false;
    }

    public bool TryGetAttributeCurrent(Entity entity, int attributeId, out float value)
    {
        if (IsActive)
        {
            int index = FindAttributeEntity(entity);
            if (index >= 0)
            {
                value = _attributeValues[index].GetCurrent(attributeId);
                return true;
            }
        }

        value = 0f;
        return false;
    }

    public void StageAttributeAdd(Entity target, int attributeId, float delta)
    {
        int index = GetOrAddAttributeEntity(target);
        var modifiers = new EffectModifiers();
        if (!modifiers.Add(attributeId, ModifierOp.Add, delta))
        {
            throw new InvalidOperationException(
                $"{CapacityExceededError}: destination=EffectModifiers, staged=1, capacity={EffectModifiers.CAPACITY}.");
        }

        EffectModifierOps.Apply(in modifiers, ref _attributeValues[index]);
        StageHighModifiers(index, target, in modifiers);
        RefreshAttributeChanged(index, attributeId);
    }

    public void StageAttributeSet(Entity target, int attributeId, float value)
    {
        int index = GetOrAddAttributeEntity(target);
        var modifiers = new EffectModifiers();
        if (!modifiers.Add(attributeId, ModifierOp.Override, value))
        {
            throw new InvalidOperationException(
                $"{CapacityExceededError}: destination=EffectModifiers, staged=1, capacity={EffectModifiers.CAPACITY}.");
        }

        EffectModifierOps.Apply(in modifiers, ref _attributeValues[index]);

        RefreshAttributeChanged(index, attributeId);
    }

    public void StageModifiers(Entity target, in EffectModifiers modifiers)
    {
        int index = GetOrAddAttributeEntity(target);
        EffectModifierOps.Apply(in modifiers, ref _attributeValues[index]);

        for (int i = 0; i < modifiers.Count; i++)
        {
            RefreshAttributeChanged(index, modifiers.Get(i).AttributeId);
        }
    }

    public void StageEffectRequest(in EffectRequest request)
    {
        RequireActive();
        if (_effectRequests == null)
        {
            throw new InvalidOperationException("GAS.GRAPH.ERR.MissingEffectRequestQueue");
        }
        if (_effectRequestCount >= _maxEffectRequestCapacity ||
            _effectRequestCount >= _effectRequests.AvailableCapacity)
        {
            throw new InvalidOperationException(
                $"{CapacityExceededError}: destination=EffectRequestQueue, staged={_effectRequestCount + 1}, available={_effectRequests.AvailableCapacity}.");
        }

        EnsureEffectRequestCapacity(_effectRequestCount + 1);
        _stagedEffectRequests[_effectRequestCount++] = request;
    }

    public void StageFanOutCommand(in FanOutCommand command)
    {
        if (command.PayloadEffectTemplateId <= 0)
        {
            return;
        }

        StageEffectRequest(new EffectRequest
        {
            RootId = command.RootId,
            Source = TargetResolverFanOutHelper.ResolveSlot(command.ContextMapping.PayloadSource, in command),
            Target = TargetResolverFanOutHelper.ResolveSlot(command.ContextMapping.PayloadTarget, in command),
            TargetContext = TargetResolverFanOutHelper.ResolveSlot(command.ContextMapping.PayloadTargetContext, in command),
            TemplateId = command.PayloadEffectTemplateId,
        });
    }

    public void StageSpawnRequest(in RuntimeEntitySpawnRequest request)
    {
        RequireActive();
        if (_spawnRequests == null)
        {
            throw new InvalidOperationException("CreateProjectile requires RuntimeEntitySpawnQueue in BuiltinHandlerExecutionContext.");
        }
        if (_spawnRequestCount >= _maxSpawnRequestCapacity ||
            _spawnRequestCount >= _spawnRequests.FreeCapacity)
        {
            throw new InvalidOperationException(
                $"{CapacityExceededError}: destination=RuntimeEntitySpawnQueue, staged={_spawnRequestCount + 1}, available={_spawnRequests.FreeCapacity}.");
        }

        EnsureSpawnRequestCapacity(_spawnRequestCount + 1);
        _stagedSpawnRequests[_spawnRequestCount++] = request;
    }

    public void StagePresentationEvent(in GasPresentationEvent presentationEvent)
    {
        RequireActive();
        if (_presentationEvents == null)
        {
            throw new InvalidOperationException(MissingPresentationEventBufferError);
        }
        if (_presentationEventCount >= _maxPresentationEventCapacity ||
            _presentationEventCount >= _presentationEvents.AvailableCapacity)
        {
            throw new InvalidOperationException(
                $"{CapacityExceededError}: destination=GasPresentationEventBuffer, staged={_presentationEventCount + 1}, available={_presentationEvents.AvailableCapacity}.");
        }

        EnsurePresentationEventCapacity(_presentationEventCount + 1);
        _stagedPresentationEvents[_presentationEventCount++] = presentationEvent;
    }

    public void StageGameplayEvent(GameplayEventBus eventBus, in GameplayEvent gameplayEvent)
    {
        RequireActive();
        if (eventBus == null)
        {
            throw new ArgumentNullException(nameof(eventBus));
        }
        if (_gameplayEventBus != null && !ReferenceEquals(_gameplayEventBus, eventBus))
        {
            throw new InvalidOperationException("GAS.EFFECT_TRANSACTION.ERR.MultipleGameplayEventBuses");
        }

        _gameplayEventBus = eventBus;
        if (_gameplayEventCount >= _maxGameplayEventCapacity ||
            _gameplayEventCount >= eventBus.AvailableNextCapacity)
        {
            throw new InvalidOperationException(
                $"{CapacityExceededError}: destination=GameplayEventBus, staged={_gameplayEventCount + 1}, available={eventBus.AvailableNextCapacity}.");
        }

        EnsureGameplayEventCapacity(_gameplayEventCount + 1);
        _stagedGameplayEvents[_gameplayEventCount++] = gameplayEvent;
    }

    public void StageGameplayEffectState(Entity entity, in GameplayEffect effect)
    {
        int index = GetOrAddGameplayEffectEntity(entity);
        _gameplayEffectValues[index] = effect;
    }

    public bool TryGetGameplayEffectState(Entity entity, out GameplayEffect effect)
    {
        int index = FindIndex(_gameplayEffectIndex, entity);
        if (index >= 0)
        {
            effect = _gameplayEffectValues[index];
            return true;
        }

        effect = default;
        return false;
    }

    public bool TryHasTag(Entity entity, int tagId, out bool hasTag)
    {
        int index = FindIndex(_tagIndex, entity);
        if (index < 0)
        {
            hasTag = false;
            return false;
        }
        if (_tagOps == null)
        {
            throw new InvalidOperationException(TagOps.MissingTagOpsError);
        }

        hasTag = _tagOps.HasTag(ref _tagValues[index], tagId, TagSense.Effective);
        return true;
    }

    public void StageGrantedTagGrant(Entity target, in EffectGrantedTags grantedTags, int stackCount)
    {
        RequireActive();
        if (!_world.IsAlive(target) || grantedTags.Count <= 0)
        {
            return;
        }
        if (_tagOps == null)
        {
            throw new InvalidOperationException(TagOps.MissingTagOpsError);
        }

        int index = GetOrAddTagEntity(target);
        bool changed = false;
        for (int grantIndex = 0; grantIndex < grantedTags.Count; grantIndex++)
        {
            TagContribution contribution = grantedTags.Get(grantIndex);
            int amount = contribution.Compute(stackCount);
            for (int repeat = 0; repeat < amount; repeat++)
            {
                if (!_tagOps.AddTag(
                    ref _tagValues[index],
                    ref _tagCountValues[index],
                    contribution.TagId,
                    ref _tagDirtyValues[index]))
                {
                    throw new InvalidOperationException(TagOps.RuleRejectedError);
                }

                changed = true;
            }
        }

        if (changed)
        {
            StageDirtyEntity(target);
        }
    }

    public void StageGrantedTagRevoke(Entity target, in EffectGrantedTags grantedTags, int stackCount)
    {
        RequireActive();
        if (!_world.IsAlive(target) || grantedTags.Count <= 0)
        {
            return;
        }
        if (_tagOps == null)
        {
            throw new InvalidOperationException(TagOps.MissingTagOpsError);
        }

        int index = GetOrAddTagEntity(target);
        bool changed = false;
        for (int grantIndex = 0; grantIndex < grantedTags.Count; grantIndex++)
        {
            TagContribution contribution = grantedTags.Get(grantIndex);
            int amount = contribution.Compute(stackCount);
            for (int repeat = 0; repeat < amount; repeat++)
            {
                changed |= _tagOps.RemoveTag(
                    ref _tagValues[index],
                    ref _tagCountValues[index],
                    contribution.TagId,
                    ref _tagDirtyValues[index]);
            }
        }

        if (changed)
        {
            StageDirtyEntity(target);
        }
    }

    public bool StageActiveEffectRemoval(Entity target, Entity effect)
    {
        RequireActive();
        if (!_world.IsAlive(target) || !_world.Has<ActiveEffectContainer>(target))
        {
            return false;
        }

        int index = GetOrAddActiveEffectEntity(target);
        int countBefore = _activeEffectValues[index].Count;
        _activeEffectValues[index].Remove(effect);
        return _activeEffectValues[index].Count != countBefore;
    }

    public bool TryGetActiveEffectContainer(Entity target, out ActiveEffectContainer container)
    {
        int index = FindIndex(_activeEffectIndex, target);
        if (index >= 0)
        {
            container = _activeEffectValues[index];
            return true;
        }
        if (_world.IsAlive(target) && _world.Has<ActiveEffectContainer>(target))
        {
            container = _world.Get<ActiveEffectContainer>(target);
            return true;
        }

        container = default;
        return false;
    }

    public void StageEffectDestroy(Entity effect)
    {
        RequireActive();
        if (!_world.IsAlive(effect) || (_destroyedEffectIndex != null && _destroyedEffectIndex.Contains(effect)))
        {
            return;
        }
        if (_destroyedEffectCount >= _maxAttributeEntityCapacity)
        {
            throw new InvalidOperationException(
                $"{CapacityExceededError}: destination=DestroyedEffects, staged={_destroyedEffectCount + 1}, capacity={_maxAttributeEntityCapacity}.");
        }

        EnsureDestroyedEffectCapacity(_destroyedEffectCount + 1);
        _destroyedEffectIndex!.Add(effect, _destroyedEffectCount);

        _destroyedEffects[_destroyedEffectCount++] = effect;
    }

    public bool TryReadBlackboardFloat(Entity entity, int keyId, out float value)
    {
        int index = FindIndex(_blackboardFloatIndex, entity);
        if (index >= 0) return _blackboardFloatValues[index].TryGet(keyId, out value);
        value = default;
        return false;
    }

    public bool TryReadBlackboardInt(Entity entity, int keyId, out int value)
    {
        int index = FindIndex(_blackboardIntIndex, entity);
        if (index >= 0) return _blackboardIntValues[index].TryGet(keyId, out value);
        value = default;
        return false;
    }

    public bool TryReadBlackboardEntity(Entity entity, int keyId, out Entity value)
    {
        int index = FindIndex(_blackboardEntityIndex, entity);
        if (index >= 0) return _blackboardEntityValues[index].TryGet(keyId, out value);
        value = default;
        return false;
    }

    public void StageBlackboardFloat(Entity entity, int keyId, float value)
    {
        int index = GetOrAddBlackboardFloatEntity(entity);
        bool existed = _blackboardFloatValues[index].TryGet(keyId, out _);
        int countBefore = _blackboardFloatValues[index].Count;
        _blackboardFloatValues[index].Set(keyId, value);
        if (!existed && _blackboardFloatValues[index].Count == countBefore)
        {
            throw BlackboardCapacityExceeded(nameof(BlackboardFloatBuffer), entity, keyId);
        }
    }

    public void StageBlackboardInt(Entity entity, int keyId, int value)
    {
        int index = GetOrAddBlackboardIntEntity(entity);
        bool existed = _blackboardIntValues[index].TryGet(keyId, out _);
        int countBefore = _blackboardIntValues[index].Count;
        _blackboardIntValues[index].Set(keyId, value);
        if (!existed && _blackboardIntValues[index].Count == countBefore)
        {
            throw BlackboardCapacityExceeded(nameof(BlackboardIntBuffer), entity, keyId);
        }
    }

    public void StageBlackboardEntity(Entity entity, int keyId, Entity value)
    {
        int index = GetOrAddBlackboardEntityEntity(entity);
        bool existed = _blackboardEntityValues[index].TryGet(keyId, out _);
        int countBefore = _blackboardEntityValues[index].Count;
        _blackboardEntityValues[index].Set(keyId, value);
        if (!existed && _blackboardEntityValues[index].Count == countBefore)
        {
            throw BlackboardCapacityExceeded(nameof(BlackboardEntityBuffer), entity, keyId);
        }
    }

    public void StageEffectCancellation(Entity target, int templateId)
    {
        RequireActive();
        if (!_world.IsAlive(target) || templateId <= 0 || !TryGetActiveEffectContainer(target, out ActiveEffectContainer container))
        {
            return;
        }

        for (int i = 0; i < container.Count; i++)
        {
            Entity effect = container.GetEntity(i);
            if (!_world.IsAlive(effect) ||
                !_world.Has<EffectTemplateRef>(effect) ||
                !_world.Has<GameplayEffect>(effect) ||
                _world.Get<EffectTemplateRef>(effect).TemplateId != templateId ||
                (_cancelledEffectIndex != null && _cancelledEffectIndex.Contains(effect)))
            {
                continue;
            }
            if (_cancelledEffectCount >= _maxAttributeEntityCapacity)
            {
                throw new InvalidOperationException(
                    $"{CapacityExceededError}: destination=EffectCancellations, staged={_cancelledEffectCount + 1}, capacity={_maxAttributeEntityCapacity}.");
            }

            EnsureCancelledEffectCapacity(_cancelledEffectCount + 1);
            _cancelledEffectIndex!.Add(effect, _cancelledEffectCount);

            _cancelledEffects[_cancelledEffectCount++] = effect;
            GameplayEffect gameplayEffect = TryGetGameplayEffectState(effect, out GameplayEffect stagedEffect)
                ? stagedEffect
                : _world.Get<GameplayEffect>(effect);
            if (gameplayEffect.AggregatesModifiers)
            {
                StageAggregateDirty(target);
            }
        }
    }

    public void StageAggregateDirty(Entity target)
    {
        RequireActive();
        if (_aggregateDirty == null)
        {
            throw new InvalidOperationException(AttributeAggregateDirtyRegistry.MissingRegistryError);
        }
        if (!_world.IsAlive(target))
        {
            throw new InvalidOperationException(
                $"GAS.EFFECT_TRANSACTION.ERR.AggregateTargetInvalid: entity={target.Id}.");
        }
        if (_aggregateDirtyIndex != null && _aggregateDirtyIndex.Contains(target))
        {
            return;
        }
        if (_aggregateDirtyCount >= _maxAttributeEntityCapacity)
        {
            throw new InvalidOperationException(
                $"{CapacityExceededError}: destination=AggregateDirtyTargets, staged={_aggregateDirtyCount + 1}, capacity={_maxAttributeEntityCapacity}.");
        }
        EnsureAggregateDirtyCapacity(_aggregateDirtyCount + 1);
        _aggregateDirtyIndex!.Add(target, _aggregateDirtyCount);
        _aggregateDirtyEntities[_aggregateDirtyCount++] = target;
    }

    public unsafe void StageListenerRegistration(
        in EffectContext context,
        in EffectPhaseListenerBuffer setup,
        int ownerEffectId)
    {
        RequireActive();
        EffectPhaseListenerContract.RequireValidCount(setup.Count, EffectPhaseListenerBuffer.CAPACITY);
        if (setup.Count <= 0)
        {
            return;
        }
        for (int listenerIndex = 0; listenerIndex < setup.Count; listenerIndex++)
        {
            EffectPhaseListenerContract.RequireValidRegistration(
                setup.ListenCategoryIds[listenerIndex],
                setup.ListenEffectIds[listenerIndex],
                (EffectPhaseId)setup.Phases[listenerIndex],
                (PhaseListenerScope)setup.Scopes[listenerIndex],
                (PhaseListenerActionFlags)setup.ActionFlags[listenerIndex],
                setup.GraphProgramIds[listenerIndex],
                setup.EventTagIds[listenerIndex]);
        }
        if (_listenerRegistrationCount >= _maxAttributeEntityCapacity)
        {
            throw new InvalidOperationException(
                $"{CapacityExceededError}: destination=ListenerRegistrations, staged={_listenerRegistrationCount + 1}, capacity={_maxAttributeEntityCapacity}.");
        }

        EnsureListenerRegistrationCapacity(_listenerRegistrationCount + 1);
        _listenerRegistrations[_listenerRegistrationCount++] = new ListenerRegistration
        {
            Context = context,
            Setup = setup,
            OwnerEffectId = ownerEffectId,
        };
    }

    public void StageListenerRemoval(in EffectContext context, int ownerEffectId)
    {
        RequireActive();
        StageListenerRemoval(context.Target, ownerEffectId);
        if (context.Source != context.Target)
        {
            StageListenerRemoval(context.Source, ownerEffectId);
        }
    }

    private void StageListenerRemoval(Entity entity, int ownerEffectId)
    {
        if (!_world.IsAlive(entity) || !_world.Has<EffectPhaseListenerBuffer>(entity))
        {
            return;
        }
        if (_listenerRemovalIndex != null && _listenerRemovalIndex.Contains(entity, ownerEffectId))
        {
            return;
        }
        if (_listenerRemovalCount >= _maxListenerEntityCapacity)
        {
            throw new InvalidOperationException(
                $"{CapacityExceededError}: destination=ListenerRemovals, staged={_listenerRemovalCount + 1}, capacity={_maxListenerEntityCapacity}.");
        }

        EnsureListenerRemovalCapacity(_listenerRemovalCount + 1);
        _listenerRemovalIndex!.Add(entity, ownerEffectId, _listenerRemovalCount);
        _listenerRemovals[_listenerRemovalCount++] = new ListenerRemoval
        {
            Entity = entity,
            OwnerEffectId = ownerEffectId,
        };
    }

    public void StageDirtyEntity(Entity entity)
    {
        RequireActive();
        if (!_world.IsAlive(entity) || !_world.Has<DirtyFlags>(entity))
        {
            throw new InvalidOperationException(TagOps.MissingDirtyFlagsError);
        }

        if (_dirtyIndex != null && _dirtyIndex.Contains(entity))
        {
            return;
        }

        if (_dirtyEntityCount >= _maxDirtyEntityCapacity)
        {
            throw new InvalidOperationException(
                $"{CapacityExceededError}: destination=DirtyEntityQueue, staged={_dirtyEntityCount + 1}, capacity={_maxDirtyEntityCapacity}.");
        }

        EnsureDirtyEntityCapacity(_dirtyEntityCount + 1);
        _dirtyIndex!.Add(entity, _dirtyEntityCount);

        _dirtyEntities[_dirtyEntityCount++] = entity;
    }

    public void Commit()
    {
        RequireActive();
        ValidateCommit();

        int pendingDestroyCount = _destroyedEffectCount;
        try
        {
            PrepareCommitState();
            // 脏标记随世界写入阶段一并生效（对齐旧 tag 经 _structuralCommands 回放的生效时机），
            // existed 位在此刻随 MarkDirty 的翻转结果落账，供回滚判定“本事务新标脏”。
            _worldCommitStarted = true;
            for (int i = 0; i < _aggregateDirtyCount; i++)
            {
                _aggregateDirtyExisted[i] = !_aggregateDirty!.MarkDirty(_aggregateDirtyEntities[i]);
            }

            if (_structuralCommands is { Size: > 0 })
            {
                _structuralCommands.Playback(_world);
            }

            if (_attributeCount > 0 && _tagOps == null)
            {
                throw new InvalidOperationException(TagOps.MissingTagOpsError);
            }

            for (int i = 0; i < _attributeCount; i++)
            {
                if (_attributeChangedMasks[i] == 0UL)
                {
                    continue;
                }

                Entity entity = _attributeEntities[i];
                CommitAttributeWritesForTarget(
                    entity,
                    _attributeChangedMasks[i],
                    !_attributeChangedExisted[i],
                    _attributeChangedValues[i],
                    ref _attributeValues[i],
                    ref _attributeOriginalValues[i]);
                CommitHighStagedOps(i);

            }
            for (int i = 0; i < _tagEntityCount; i++)
            {
                Entity entity = _tagEntities[i];
                _world.Get<GameplayTagContainer>(entity) = _tagValues[i];
                _world.Get<TagCountContainer>(entity) = _tagCountValues[i];
                _world.Get<DirtyFlags>(entity) = _tagDirtyValues[i];
            }
            for (int i = 0; i < _activeEffectCount; i++)
            {
                _world.Get<ActiveEffectContainer>(_activeEffectEntities[i]) = _activeEffectValues[i];
            }
            for (int i = 0; i < _gameplayEffectCount; i++)
            {
                _world.Get<GameplayEffect>(_gameplayEffectEntities[i]) = _gameplayEffectValues[i];
            }

            for (int i = 0; i < _blackboardFloatCount; i++)
            {
                _world.Get<BlackboardFloatBuffer>(_blackboardFloatEntities[i]) = _blackboardFloatValues[i];
            }
            for (int i = 0; i < _blackboardIntCount; i++)
            {
                _world.Get<BlackboardIntBuffer>(_blackboardIntEntities[i]) = _blackboardIntValues[i];
            }
            for (int i = 0; i < _blackboardEntityCount; i++)
            {
                _world.Get<BlackboardEntityBuffer>(_blackboardEntityEntities[i]) = _blackboardEntityValues[i];
            }
            for (int i = 0; i < _cancelledEffectCount; i++)
            {
                _world.Get<GameplayEffect>(_cancelledEffects[i]).CancelRequested = true;
            }

            if (DueWheel != null)
            {
                for (int i = 0; i < _cancelledEffectCount; i++)
                {
                    DueWheel.ForceVisit(_cancelledEffects[i]);
                }
            }
            for (int i = 0; i < _listenerEntityCount; i++)
            {
                _world.Get<EffectPhaseListenerBuffer>(_listenerEntities[i]) = _listenerValues[i];
            }
            for (int i = 0; i < _relationParentCount; i++)
            {
                if (_relationParentExisted[i] || _relationParentShouldExist[i])
                {
                    _world.Get<ChildrenBuffer>(_relationParentEntities[i]) = _relationParentValues[i];
                }
            }
            for (int i = 0; i < _relationChildCount; i++)
            {
                Entity subject = _relationChildEntities[i];
                if (_relationDetachRequested[i])
                {
                    // 结构删除已在 PrepareRelationValues 入 _structuralCommands 并回放；
                    // 这里只落 detach 的落位写（周界环走 snap 通道）。
                    if (_relationSnapPositions[i])
                    {
                        _world.Get<WorldPositionCm>(subject) = _relationWorldPositionValues[i];
                        _world.Get<PreviousWorldPositionCm>(subject) = _relationPreviousPositionValues[i];
                    }

                    continue;
                }

                _world.Get<ChildOf>(subject) = _relationChildValues[i];
                if (_relationAttachedStaged[i])
                {
                    _world.Get<Ludots.Core.Components.AttachedLocalPose>(subject) = _relationAttachedValues[i];
                }
                if (_relationFacingWrite[i])
                {
                    _world.Get<FacingDirection>(subject) = _relationFacingValues[i];
                }
                if (_relationSnapPositions[i])
                {
                    _world.Get<WorldPositionCm>(subject) = _relationWorldPositionValues[i];
                    _world.Get<PreviousWorldPositionCm>(subject) = _relationPreviousPositionValues[i];
                }
            }

            ApplyStagedRelationshipLinks();
            CaptureExternalWriteCheckpoints();
            _externalCommitStarted = true;
            for (int i = 0; i < _dirtyEntityCount; i++)
            {
                _tagOps!.MarkDirtyEntity(_world, _dirtyEntities[i]);
            }
            for (int i = 0; i < _effectRequestCount; i++)
            {
                _effectRequests!.Publish(_stagedEffectRequests[i]);
            }
            for (int i = 0; i < _spawnRequestCount; i++)
            {
                if (!_spawnRequests!.TryEnqueue(_stagedSpawnRequests[i]))
                {
                    throw new InvalidOperationException(
                        "GAS.EFFECT_TRANSACTION.ERR.ValidatedSpawnCommitFailed");
                }
            }
            for (int i = 0; i < _presentationEventCount; i++)
            {
                _presentationEvents!.Publish(_stagedPresentationEvents[i]);
            }
            for (int i = 0; i < _gameplayEventCount; i++)
            {
                _gameplayEventBus!.Publish(_stagedGameplayEvents[i]);
            }
            if (_rootBudget != null)
            {
                _rootBudget.CommitWrites(in _rootBudgetCheckpoint);
            }

            End();
            LandStagedDestroys(pendingDestroyCount);
        }
        catch
        {
            if (IsActive)
            {
                Rollback();
            }

            throw;
        }
    }

    public void Rollback()
    {
        if (!IsActive)
        {
            return;
        }

        _relationshipLinks?.RollbackIfApplied();
        if (_externalCommitStarted)
        {
            RollbackExternalWrites();
        }
        if (_worldCommitStarted)
        {
            RollbackWorldWrites();
        }
        RollbackStagedAuthorityPendings();
        ResetAbortedStructuralCommands();
        if (_rootBudget != null)
        {
            _rootBudget.RollbackWrites(in _rootBudgetCheckpoint);
        }

        End();
    }

    /// <summary>撤销本事务 stage 的写权待结算切换：attach/detach 授予或归还从未生效，必须从仲裁器摘除。</summary>
    private void RollbackStagedAuthorityPendings()
    {
        if (_poseAuthorityArbiter == null)
        {
            return;
        }

        for (int i = 0; i < _relationChildCount; i++)
        {
            if (!_relationAuthorityPendingAttached[i] && !_relationAuthorityPendingHandback[i])
            {
                continue;
            }

            _poseAuthorityArbiter.RemovePendingTransition(_relationChildEntities[i]);
        }
    }

    private int GetOrAddAttributeEntity(Entity entity)
    {
        RequireActive();
        int existing = FindAttributeEntity(entity);
        if (existing >= 0)
        {
            return existing;
        }
        if (!_world.IsAlive(entity) || !_world.Has<AttributeBuffer>(entity))
        {
            throw new InvalidOperationException(
                $"{AttributeTargetInvalidError}: entity={entity.Id}.");
        }
        if (_tagOps == null)
        {
            throw new InvalidOperationException(TagOps.MissingTagOpsError);
        }
        if (!_world.Has<DirtyFlags>(entity))
        {
            throw new InvalidOperationException(TagOps.MissingDirtyFlagsError);
        }
        if (_attributeCount >= _maxAttributeEntityCapacity)
        {
            throw new InvalidOperationException(
                $"{CapacityExceededError}: destination=AttributeTargets, staged={_attributeCount + 1}, capacity={_maxAttributeEntityCapacity}.");
        }

        EnsureAttributeCapacity(_attributeCount + 1);
        int index = _attributeCount++;
        _attributeEntities[index] = entity;
        _attributeIndex!.Add(entity, index);
        _attributeOriginalValues[index] = _world.Get<AttributeBuffer>(entity);
        CaptureHighOriginalRow(index, entity);

        _attributeValues[index] = _attributeOriginalValues[index];
        _attributeChangedMasks[index] = 0UL;
        StageDirtyEntity(entity);
        return index;
    }

    private int GetOrAddGameplayEffectEntity(Entity entity)
    {
        RequireActive();
        int existing = FindIndex(_gameplayEffectIndex, entity);
        if (existing >= 0)
        {
            return existing;
        }
        if (!_world.IsAlive(entity) || !_world.Has<GameplayEffect>(entity))
        {
            throw new InvalidOperationException(
                $"GAS.EFFECT_TRANSACTION.ERR.GameplayEffectInvalid: entity={entity.Id}.");
        }
        if (_gameplayEffectCount >= _maxAttributeEntityCapacity)
        {
            throw new InvalidOperationException(
                $"{CapacityExceededError}: destination=GameplayEffects, staged={_gameplayEffectCount + 1}, capacity={_maxAttributeEntityCapacity}.");
        }

        EnsureGameplayEffectCapacity(_gameplayEffectCount + 1);
        int index = _gameplayEffectCount++;
        _gameplayEffectEntities[index] = entity;
        _gameplayEffectIndex!.Add(entity, index);
        _gameplayEffectOriginalValues[index] = _world.Get<GameplayEffect>(entity);
        _gameplayEffectValues[index] = _gameplayEffectOriginalValues[index];
        return index;
    }

    private int GetOrAddTagEntity(Entity entity)
    {
        RequireActive();
        int existing = FindIndex(_tagIndex, entity);
        if (existing >= 0)
        {
            return existing;
        }
        if (!_world.IsAlive(entity) ||
            !_world.Has<GameplayTagContainer>(entity) ||
            !_world.Has<TagCountContainer>(entity) ||
            !_world.Has<DirtyFlags>(entity))
        {
            throw new InvalidOperationException(TagOps.MissingDirtyFlagsError);
        }
        if (_tagEntityCount >= _maxAttributeEntityCapacity)
        {
            throw new InvalidOperationException(
                $"{CapacityExceededError}: destination=TagEntities, staged={_tagEntityCount + 1}, capacity={_maxAttributeEntityCapacity}.");
        }

        EnsureTagEntityCapacity(_tagEntityCount + 1);
        int index = _tagEntityCount++;
        _tagEntities[index] = entity;
        _tagIndex!.Add(entity, index);
        _tagOriginalValues[index] = _world.Get<GameplayTagContainer>(entity);
        _tagValues[index] = _tagOriginalValues[index];
        _tagCountOriginalValues[index] = _world.Get<TagCountContainer>(entity);
        _tagCountValues[index] = _tagCountOriginalValues[index];
        _tagDirtyOriginalValues[index] = _world.Get<DirtyFlags>(entity);
        _tagDirtyValues[index] = _tagDirtyOriginalValues[index];
        return index;
    }

    private int GetOrAddActiveEffectEntity(Entity entity)
    {
        RequireActive();
        int existing = FindIndex(_activeEffectIndex, entity);
        if (existing >= 0)
        {
            return existing;
        }
        if (!_world.IsAlive(entity) || !_world.Has<ActiveEffectContainer>(entity))
        {
            throw new InvalidOperationException(
                $"GAS.EFFECT_TRANSACTION.ERR.ActiveEffectContainerInvalid: entity={entity.Id}.");
        }
        if (_activeEffectCount >= _maxAttributeEntityCapacity)
        {
            throw new InvalidOperationException(
                $"{CapacityExceededError}: destination=ActiveEffectContainers, staged={_activeEffectCount + 1}, capacity={_maxAttributeEntityCapacity}.");
        }

        EnsureActiveEffectCapacity(_activeEffectCount + 1);
        int index = _activeEffectCount++;
        _activeEffectEntities[index] = entity;
        _activeEffectIndex!.Add(entity, index);
        _activeEffectOriginalValues[index] = _world.Get<ActiveEffectContainer>(entity);
        _activeEffectValues[index] = _activeEffectOriginalValues[index];
        return index;
    }

    private int GetOrAddBlackboardFloatEntity(Entity entity)
    {
        RequireActive();
        int index = FindIndex(_blackboardFloatIndex, entity);
        if (index >= 0) return index;
        ValidateBlackboardEntity<BlackboardFloatBuffer>(entity);
        if (_blackboardFloatCount >= _maxAttributeEntityCapacity) throw StagingCapacityExceeded(nameof(BlackboardFloatBuffer));
        EnsureBlackboardFloatCapacity(_blackboardFloatCount + 1);
        index = _blackboardFloatCount++;
        _blackboardFloatEntities[index] = entity;
        _blackboardFloatIndex!.Add(entity, index);
        _blackboardFloatOriginalValues[index] = _world.Get<BlackboardFloatBuffer>(entity);
        _blackboardFloatValues[index] = _blackboardFloatOriginalValues[index];
        return index;
    }

    private int GetOrAddBlackboardIntEntity(Entity entity)
    {
        RequireActive();
        int index = FindIndex(_blackboardIntIndex, entity);
        if (index >= 0) return index;
        ValidateBlackboardEntity<BlackboardIntBuffer>(entity);
        if (_blackboardIntCount >= _maxAttributeEntityCapacity) throw StagingCapacityExceeded(nameof(BlackboardIntBuffer));
        EnsureBlackboardIntCapacity(_blackboardIntCount + 1);
        index = _blackboardIntCount++;
        _blackboardIntEntities[index] = entity;
        _blackboardIntIndex!.Add(entity, index);
        _blackboardIntOriginalValues[index] = _world.Get<BlackboardIntBuffer>(entity);
        _blackboardIntValues[index] = _blackboardIntOriginalValues[index];
        return index;
    }

    private int GetOrAddBlackboardEntityEntity(Entity entity)
    {
        RequireActive();
        int index = FindIndex(_blackboardEntityIndex, entity);
        if (index >= 0) return index;
        ValidateBlackboardEntity<BlackboardEntityBuffer>(entity);
        if (_blackboardEntityCount >= _maxAttributeEntityCapacity) throw StagingCapacityExceeded(nameof(BlackboardEntityBuffer));
        EnsureBlackboardEntityCapacity(_blackboardEntityCount + 1);
        index = _blackboardEntityCount++;
        _blackboardEntityEntities[index] = entity;
        _blackboardEntityIndex!.Add(entity, index);
        _blackboardEntityOriginalValues[index] = _world.Get<BlackboardEntityBuffer>(entity);
        _blackboardEntityValues[index] = _blackboardEntityOriginalValues[index];
        return index;
    }

    private void ValidateBlackboardEntity<T>(Entity entity)
    {
        if (!_world.IsAlive(entity) || !_world.Has<T>(entity))
        {
            throw new InvalidOperationException(
                $"GAS.EFFECT_TRANSACTION.ERR.MissingBlackboard: entity={entity.Id}, component={typeof(T).Name}.");
        }
    }

    private InvalidOperationException StagingCapacityExceeded(string destination)
    {
        return new InvalidOperationException(
            $"{CapacityExceededError}: destination={destination}Targets.");
    }

    private InvalidOperationException BlackboardCapacityExceeded(string destination, Entity entity, int keyId)
    {
        return new InvalidOperationException(
            $"{CapacityExceededError}: destination={destination}, entity={entity.Id}, keyId={keyId}.");
    }

    private int FindAttributeEntity(Entity entity) => FindIndex(_attributeIndex, entity);

    private void RefreshAttributeChanged(int index, int attributeId)
    {
        if ((uint)attributeId >= AttributeBuffer.MAX_ATTRS)
        {
            return;
        }
        ulong bit = 1UL << attributeId;
        bool currentChanged = _attributeValues[index].GetCurrent(attributeId) !=
            _attributeOriginalValues[index].GetCurrent(attributeId);
        bool baseChanged = ReadRawBase(ref _attributeValues[index], attributeId) !=
            ReadRawBase(ref _attributeOriginalValues[index], attributeId);
        if (currentChanged || baseChanged)
        {
            _attributeChangedMasks[index] |= bit;
        }
        else
        {
            _attributeChangedMasks[index] &= ~bit;
        }
    }

    // —— RFC-0067 P1 高槽位（≥64）事务车道：懒分配原始/暂存行，零高内容时零开销 ——

    private void CaptureHighOriginalRow(int index, Entity entity)
    {
        var store = WorldAttributeStoreAmbient.Current;
        if (store == null || !store.TryGetRow(entity, out int row))
        {
            return;
        }

        int slots = store.SlotCount - Components.AttributeBuffer.MAX_ATTRS;
        if (slots <= 0)
        {
            return;
        }

        _highOriginalBase[index] = new float[slots];
        _highOriginalCap[index] = new float[slots];
        _highOriginalCurrent[index] = new float[slots];
        store.CopyRowTo(row, _highOriginalBase[index]!, _highOriginalCap[index]!, _highOriginalCurrent[index]!, Components.AttributeBuffer.MAX_ATTRS);
    }

    private void StageHighModifiers(int index, Entity entity, in EffectModifiers modifiers)
    {
        bool hasHigh = false;
        for (int i = 0; i < modifiers.Count; i++)
        {
            if (modifiers.Get(i).AttributeId >= Components.AttributeBuffer.MAX_ATTRS)
            {
                hasHigh = true;
                break;
            }
        }

        if (!hasHigh)
        {
            return;
        }

        var store = WorldAttributeStoreAmbient.Current
            ?? throw new InvalidOperationException(
                "GAS.CAPACITY.ERR.HighLaneUnavailable: 事务暂存 attributeId >= 64 需要世界列存（RFC-0067 P1）。");
        int row = store.EnsureRow(entity);
        _highStagedCurrent[index] ??= new float[store.SlotCount - Components.AttributeBuffer.MAX_ATTRS];
        float[] staged = _highStagedCurrent[index]!;
        int first = Components.AttributeBuffer.MAX_ATTRS;
        for (int slot = first; slot < store.SlotCount; slot++)
        {
            staged[slot - first] = store.GetCurrent(row, slot);
        }

        for (int i = 0; i < modifiers.Count; i++)
        {
            var mod = modifiers.Get(i);
            if (mod.AttributeId < first)
            {
                continue;
            }

            float current = staged[mod.AttributeId - first];
            float value = mod.Operation switch
            {
                Components.ModifierOp.Add => current + mod.Value,
                Components.ModifierOp.Multiply => current * mod.Value,
                _ => mod.Value,
            };
            staged[mod.AttributeId - first] = value;
            _highStagedOps.Add((index, mod.AttributeId, value));
        }
    }

    private void CommitHighStagedOps(int index)
    {
        if (_highStagedOps.Count == 0 || _highOriginalCurrent[index] == null)
        {
            return;
        }

        Entity entity = _attributeEntities[index];
        for (int op = 0; op < _highStagedOps.Count; op++)
        {
            if (_highStagedOps[op].Index != index)
            {
                continue;
            }

            AttributeMutationOps.SetCurrent(_world, entity, _highStagedOps[op].Slot, _highStagedOps[op].Value, _tagOps!);
        }
    }

    private void RollbackHighRow(int index, Entity entity)
    {
        if (_highOriginalCurrent[index] == null)
        {
            return;
        }

        var store = WorldAttributeStoreAmbient.Current;
        if (store == null || !store.TryGetRow(entity, out int row))
        {
            return;
        }

        store.RestoreRowFrom(row, _highOriginalBase[index]!, _highOriginalCap[index]!, _highOriginalCurrent[index]!, Components.AttributeBuffer.MAX_ATTRS);
    }

    private static unsafe float ReadRawBase(ref AttributeBuffer buffer, int attributeId)
    {
        return buffer.BaseValues[attributeId];
    }

    /// <summary>
    /// 提交期单目标属性写回的批形态：与逐属性 AttributeMutationOps.SetCurrent 链的
    /// 可观测结果逐项一致（同值数学、同 before==after 早退、同脏位/变更位、同 Track 与
    /// 聚合脏集合），但把 per-attribute 的实体/组件解析、DirtyEntityQueue Track 与聚合
    /// 脏标收敛为 per-target 一次；缺席的 GameplayAttributeChangedBits 由本方法前置
    /// World.Add 一次挂载（替原结构命令回放）。NotifyComponentChanged 的触发次数因此
    /// 从逐属性降为逐目标——订阅方（派生索引、空间包围盒）均为幂等集合收集，最终态不变。
    /// 写回失败不再有 SetCurrent 的内部局部回滚副本：外层 Commit 的 catch 走整事务
    /// RollbackWorldWrites，从暂存原件恢复，最终状态与旧路径一致。
    /// </summary>
    private void CommitAttributeWritesForTarget(
        Entity entity,
        ulong changedMask,
        bool changedBitsNeedsAttach,
        GameplayAttributeChangedBits stagedChangedBits,
        ref AttributeBuffer staged,
        ref AttributeBuffer original)
    {
        if (!_world.IsAlive(entity) || !_world.Has<AttributeBuffer>(entity))
        {
            return;
        }

        if (!_world.Has<DirtyFlags>(entity))
        {
            throw new InvalidOperationException(
                $"{TagOps.MissingDirtyFlagsError}: entity={entity.Id}, operation=CommitAttributeWritesForTarget.");
        }

        if (changedBitsNeedsAttach)
        {
            _world.Add(entity, stagedChangedBits);
        }

        ref AttributeBuffer buffer = ref _world.Get<AttributeBuffer>(entity);
        ref DirtyFlags dirty = ref _world.Get<DirtyFlags>(entity);
        bool anyCurrentChanged = false;
        for (int attributeId = 0; attributeId < AttributeBuffer.MAX_ATTRS; attributeId++)
        {
            if ((changedMask & (1UL << attributeId)) == 0UL)
            {
                continue;
            }

            float stagedBase = ReadRawBase(ref staged, attributeId);
            if (stagedBase != ReadRawBase(ref original, attributeId))
            {
                AttributeMutationOps.SetBase(_world, entity, attributeId, stagedBase, _tagOps!);
                buffer = ref _world.Get<AttributeBuffer>(entity);
                dirty = ref _world.Get<DirtyFlags>(entity);
            }

            float before = buffer.GetCurrent(attributeId);
            buffer.SetCurrent(attributeId, staged.GetCurrent(attributeId));
            if (before == buffer.GetCurrent(attributeId))
            {
                continue;
            }

            dirty.MarkAttributeDirty(attributeId);
            if (!_world.Has<GameplayAttributeChangedBits>(entity))
            {
                // World.Add 触发结构迁移，缓存的组件 ref 必须重取。
                _world.Add(entity, stagedChangedBits);
                buffer = ref _world.Get<AttributeBuffer>(entity);
                dirty = ref _world.Get<DirtyFlags>(entity);
            }

            _world.Get<GameplayAttributeChangedBits>(entity).Mark(attributeId);
            anyCurrentChanged = true;
        }

        if (anyCurrentChanged)
        {
            _tagOps!.MarkDirtyEntity(_world, entity);
            if (_world.Has<ActiveEffectContainer>(entity))
            {
                (_tagOps.AggregateDirty ?? throw new InvalidOperationException(AttributeAggregateDirtyRegistry.MissingRegistryError))
                    .MarkDirty(entity);
            }
        }
    }

    private void ValidateCommit()
    {
        for (int i = 0; i < _attributeCount; i++)
        {
            Entity entity = _attributeEntities[i];
            if (!_world.IsAlive(entity) ||
                !_world.Has<AttributeBuffer>(entity) ||
                !_world.Has<DirtyFlags>(entity))
            {
                throw new InvalidOperationException(
                    $"{AttributeTargetInvalidError}: entity={entity.Id}.");
            }
        }

        if (_dirtyEntityCount > 0)
        {
            if (_tagOps == null)
            {
                throw new InvalidOperationException(TagOps.MissingTagOpsError);
            }

            int unqueuedCount = 0;
            for (int i = 0; i < _dirtyEntityCount; i++)
            {
                Entity entity = _dirtyEntities[i];
                if (!_world.IsAlive(entity) || !_world.Has<DirtyFlags>(entity))
                {
                    throw new InvalidOperationException(TagOps.MissingDirtyFlagsError);
                }
                if (_world.Get<DirtyFlags>(entity).DeferredTriggerQueued == 0)
                {
                    unqueuedCount++;
                }
            }

            DirtyEntityQueue dirtyQueue = _tagOps.DirtyEntities;
            if (unqueuedCount > dirtyQueue.Capacity - dirtyQueue.Count)
            {
                throw new InvalidOperationException(
                    $"{CapacityExceededError}: destination=DirtyEntityQueue, staged={unqueuedCount}, available={dirtyQueue.Capacity - dirtyQueue.Count}.");
            }
        }

        if (_effectRequestCount > 0 &&
            (_effectRequests == null || _effectRequestCount > _effectRequests.AvailableCapacity))
        {
            throw new InvalidOperationException(
                $"{CapacityExceededError}: destination=EffectRequestQueue, staged={_effectRequestCount}, available={_effectRequests?.AvailableCapacity ?? 0}.");
        }
        if (_presentationEventCount > 0 &&
            (_presentationEvents == null || _presentationEventCount > _presentationEvents.AvailableCapacity))
        {
            throw new InvalidOperationException(
                $"{CapacityExceededError}: destination=GasPresentationEventBuffer, staged={_presentationEventCount}, available={_presentationEvents?.AvailableCapacity ?? 0}.");
        }
        ValidateEntities<GameplayEffect>(_gameplayEffectEntities, _gameplayEffectCount);
        ValidateTagEntities();
        ValidateEntities<ActiveEffectContainer>(_activeEffectEntities, _activeEffectCount);
        if (_spawnRequestCount > 0 &&
            (_spawnRequests == null || _spawnRequestCount > _spawnRequests.FreeCapacity))
        {
            throw new InvalidOperationException(
                $"{CapacityExceededError}: destination=RuntimeEntitySpawnQueue, staged={_spawnRequestCount}, available={_spawnRequests?.FreeCapacity ?? 0}.");
        }
        if (_gameplayEventCount > 0 &&
            (_gameplayEventBus == null || _gameplayEventCount > _gameplayEventBus.AvailableNextCapacity))
        {
            throw new InvalidOperationException(
                $"{CapacityExceededError}: destination=GameplayEventBus, staged={_gameplayEventCount}, available={_gameplayEventBus?.AvailableNextCapacity ?? 0}.");
        }

        ValidateEntities<BlackboardFloatBuffer>(_blackboardFloatEntities, _blackboardFloatCount);
        ValidateEntities<BlackboardIntBuffer>(_blackboardIntEntities, _blackboardIntCount);
        ValidateEntities<BlackboardEntityBuffer>(_blackboardEntityEntities, _blackboardEntityCount);
        for (int i = 0; i < _cancelledEffectCount; i++)
        {
            if (!_world.IsAlive(_cancelledEffects[i]) || !_world.Has<GameplayEffect>(_cancelledEffects[i]))
            {
                throw new InvalidOperationException("GAS.EFFECT_TRANSACTION.ERR.CancelTargetInvalid");
            }
        }
        for (int i = 0; i < _destroyedEffectCount; i++)
        {
            if (!_world.IsAlive(_destroyedEffects[i]))
            {
                throw new InvalidOperationException(
                    $"GAS.EFFECT_TRANSACTION.ERR.DestroyedEffectInvalid: entity={_destroyedEffects[i].Id}.");
            }
        }
        for (int i = 0; i < _aggregateDirtyCount; i++)
        {
            if (!_world.IsAlive(_aggregateDirtyEntities[i]))
            {
                throw new InvalidOperationException("GAS.EFFECT_TRANSACTION.ERR.AggregateTargetInvalid");
            }
        }
        ValidateRelationState();
        ValidateListenerRegistrations();
        ValidateListenerRemovals();
    }

    private void ValidateTagEntities()
    {
        for (int i = 0; i < _tagEntityCount; i++)
        {
            Entity entity = _tagEntities[i];
            if (!_world.IsAlive(entity) ||
                !_world.Has<GameplayTagContainer>(entity) ||
                !_world.Has<TagCountContainer>(entity) ||
                !_world.Has<DirtyFlags>(entity))
            {
                throw new InvalidOperationException(
                    $"GAS.EFFECT_TRANSACTION.ERR.TagEntityInvalid: entity={entity.Id}.");
            }
        }
    }

    private void ValidateListenerRemovals()
    {
        for (int i = 0; i < _listenerRemovalCount; i++)
        {
            Entity entity = _listenerRemovals[i].Entity;
            if (!_world.IsAlive(entity) || !_world.Has<EffectPhaseListenerBuffer>(entity))
            {
                throw new InvalidOperationException(
                    $"GAS.EFFECT_TRANSACTION.ERR.ListenerTargetInvalid: entity={entity.Id}.");
            }
        }
    }

    private void ValidateEntities<T>(Entity[] entities, int count)
    {
        for (int i = 0; i < count; i++)
        {
            if (!_world.IsAlive(entities[i]) || !_world.Has<T>(entities[i]))
            {
                throw new InvalidOperationException(
                    $"GAS.EFFECT_TRANSACTION.ERR.StagedEntityInvalid: entity={entities[i].Id}, component={typeof(T).Name}.");
            }
        }
    }

    private unsafe void ValidateListenerRegistrations()
    {
        if (_listenerRegistrationCount == 0)
        {
            return;
        }

        TransactionEntityIndex registrationCounts = EnsureListenerRegistrationCountsCapacity(
            Math.Min(_maxListenerEntityCapacity, checked(_listenerRegistrationCount * 2)));
        registrationCounts.Reset();
        for (int registrationIndex = 0; registrationIndex < _listenerRegistrationCount; registrationIndex++)
        {
            ref ListenerRegistration registration = ref _listenerRegistrations[registrationIndex];
            for (int setupIndex = 0; setupIndex < registration.Setup.Count; setupIndex++)
            {
                Entity entity = registration.Setup.Scopes[setupIndex] == (byte)PhaseListenerScope.Target
                    ? registration.Context.Target
                    : registration.Context.Source;
                registrationCounts.TryGet(entity, out int count);
                registrationCounts.Set(entity, count + 1);
            }
        }

        for (int registrationIndex = 0; registrationIndex < _listenerRegistrationCount; registrationIndex++)
        {
            ref ListenerRegistration registration = ref _listenerRegistrations[registrationIndex];
            for (int setupIndex = 0; setupIndex < registration.Setup.Count; setupIndex++)
            {
                Entity entity = registration.Setup.Scopes[setupIndex] == (byte)PhaseListenerScope.Target
                    ? registration.Context.Target
                    : registration.Context.Source;
                if (!_world.IsAlive(entity))
                {
                    throw new InvalidOperationException(
                        $"GAS.EFFECT_TRANSACTION.ERR.ListenerTargetInvalid: entity={entity.Id}.");
                }
                if (!registrationCounts.TryGet(entity, out int stagedCount))
                {
                    throw new InvalidOperationException("GAS.EFFECT_TRANSACTION.ERR.ListenerRegistrationIndexMissing");
                }
                if (stagedCount < 0)
                {
                    continue;
                }

                registrationCounts.Set(entity, -1);
                int existingCount = _world.Has<EffectPhaseListenerBuffer>(entity)
                    ? _world.Get<EffectPhaseListenerBuffer>(entity).Count
                    : 0;
                if (existingCount + stagedCount > EffectPhaseListenerBuffer.CAPACITY)
                {
                    throw new InvalidOperationException(
                        $"{CapacityExceededError}: destination=EffectPhaseListenerBuffer, entity={entity.Id}, staged={stagedCount}, available={EffectPhaseListenerBuffer.CAPACITY - existingCount}.");
                }
            }
        }
    }

    private void PrepareCommitState()
    {
        EnsureStructuralCommands();
        for (int i = 0; i < _attributeCount; i++)
        {
            ulong changedMask = _attributeChangedMasks[i];
            if (changedMask == 0UL)
            {
                continue;
            }

            Entity entity = _attributeEntities[i];
            bool existed = _world.IsAlive(entity) && _world.Has<GameplayAttributeChangedBits>(entity);
            _attributeChangedExisted[i] = existed;
            _attributeChangedOriginalValues[i] = existed
                ? _world.Get<GameplayAttributeChangedBits>(entity)
                : default;
            _attributeChangedValues[i] = _attributeChangedOriginalValues[i];
            for (int attributeId = 0; attributeId < AttributeBuffer.MAX_ATTRS; attributeId++)
            {
                if ((changedMask & (1UL << attributeId)) != 0UL)
                {
                    _attributeChangedValues[i].Mark(attributeId);
                }
            }

            // 缺席组件改由提交期写回路径直接 World.Add（每次一次线性搬迁）。
            // Arch CommandBuffer 的 Playback 对同帧多实体 Add 是 O(adds x usedSets) 的
            // 重复扫描，周期履约的稠密到期流会把它放大成毫秒级。
            // 回滚不依赖正向缓冲：_attributeChangedExisted 驱动 _structuralRollbackCommands.Remove。
        }

        for (int i = 0; i < _dirtyEntityCount; i++)
        {
            _dirtyOriginalValues[i] = _world.Get<DirtyFlags>(_dirtyEntities[i]);
        }
        for (int i = 0; i < _cancelledEffectCount; i++)
        {
            _cancelledEffectOriginalValues[i] = _world.Get<GameplayEffect>(_cancelledEffects[i]).CancelRequested;
        }

        PrepareListenerValues();
        PrepareRelationValues();
    }

    private void ValidateRelationState()
    {
        for (int i = 0; i < _relationParentCount; i++)
        {
            Entity parent = _relationParentEntities[i];
            bool exists = _world.IsAlive(parent) && _world.Has<ChildrenBuffer>(parent);
            if (!_world.IsAlive(parent) ||
                exists != _relationParentExisted[i] ||
                (exists && !ChildrenBuffersEqual(
                    in _world.Get<ChildrenBuffer>(parent),
                    in _relationParentOriginalValues[i])))
            {
                throw new InvalidOperationException(
                    $"{RelationTargetInvalidError}: parent={parent.Id}.");
            }
        }
        for (int i = 0; i < _relationChildCount; i++)
        {
            Entity subject = _relationChildEntities[i];
            bool childOfExists = _world.IsAlive(subject) && _world.Has<ChildOf>(subject);
            if (!_world.IsAlive(subject) ||
                childOfExists != _relationChildExisted[i] ||
                (childOfExists &&
                 _world.Get<ChildOf>(subject).Parent != _relationChildOriginalValues[i].Parent))
            {
                throw new InvalidOperationException(
                    $"{RelationTargetInvalidError}: subject={subject.Id}.");
            }
            if (_relationSnapPositions[i] && !RelationPositionsMatchOriginal(subject, i))
            {
                throw new InvalidOperationException(
                    $"{RelationTargetInvalidError}: positionSubject={subject.Id}.");
            }
            bool attachedExists = _world.IsAlive(subject) && _world.Has<Ludots.Core.Components.AttachedLocalPose>(subject);
            if (attachedExists != _relationAttachedOriginalExisted[i] ||
                (attachedExists &&
                 !AttachedPosesEqual(
                     in _world.Get<Ludots.Core.Components.AttachedLocalPose>(subject),
                     in _relationAttachedOriginalValues[i])))
            {
                throw new InvalidOperationException(
                    $"{RelationTargetInvalidError}: attachedPoseSubject={subject.Id}.");
            }
            if (_relationFacingWrite[i] || _relationFacingOriginalExisted[i])
            {
                bool facingExists = _world.IsAlive(subject) && _world.Has<FacingDirection>(subject);
                if (facingExists != _relationFacingOriginalExisted[i] ||
                    (facingExists &&
                     _world.Get<FacingDirection>(subject).AngleRad != _relationFacingOriginalValues[i].AngleRad))
                {
                    throw new InvalidOperationException(
                        $"{RelationTargetInvalidError}: facingSubject={subject.Id}.");
                }
            }
        }
    }

    private static bool AttachedPosesEqual(
        in Ludots.Core.Components.AttachedLocalPose left,
        in Ludots.Core.Components.AttachedLocalPose right)
    {
        return left.OffsetCm == right.OffsetCm &&
               left.LocalFacingRad == right.LocalFacingRad &&
               left.OffsetRotation == right.OffsetRotation &&
               left.InheritParentFacing == right.InheritParentFacing;
    }

    private bool RelationPositionsMatchOriginal(Entity subject, int index)
    {
        bool worldPositionExists = _world.Has<WorldPositionCm>(subject);
        if (worldPositionExists != _relationWorldPositionExisted[index] ||
            (worldPositionExists &&
             !_world.Get<WorldPositionCm>(subject).Value.Equals(
                 _relationWorldPositionOriginalValues[index].Value)))
        {
            return false;
        }

        bool previousPositionExists = _world.Has<PreviousWorldPositionCm>(subject);
        if (previousPositionExists != _relationPreviousPositionExisted[index] ||
            (previousPositionExists &&
             !_world.Get<PreviousWorldPositionCm>(subject).Value.Equals(
                 _relationPreviousPositionOriginalValues[index].Value)))
        {
            return false;
        }

        Entity source = _relationSnapSourceEntities[index];
        if (!_world.IsAlive(source))
        {
            return false;
        }
        bool sourceWorldPositionExists = _world.Has<WorldPositionCm>(source);
        if (sourceWorldPositionExists != _relationSnapSourceWorldPositionExisted[index] ||
            (sourceWorldPositionExists &&
             !_world.Get<WorldPositionCm>(source).Value.Equals(
                 _relationSnapSourceWorldPositionOriginalValues[index].Value)))
        {
            return false;
        }

        bool sourcePreviousPositionExists = _world.Has<PreviousWorldPositionCm>(source);
        return sourcePreviousPositionExists == _relationSnapSourcePreviousPositionExisted[index] &&
               (!sourcePreviousPositionExists ||
                _world.Get<PreviousWorldPositionCm>(source).Value.Equals(
                    _relationSnapSourcePreviousPositionOriginalValues[index].Value));
    }

    private static bool ChildrenBuffersEqual(in ChildrenBuffer left, in ChildrenBuffer right)
    {
        if (left.Count != right.Count)
        {
            return false;
        }
        for (int i = 0; i < left.Count; i++)
        {
            if (left.Get(i) != right.Get(i))
            {
                return false;
            }
        }

        return true;
    }

    private void PrepareRelationValues()
    {
        CommandBuffer structuralCommands = EnsureStructuralCommands();
        for (int i = 0; i < _relationParentCount; i++)
        {
            if (_relationParentShouldExist[i] && !_relationParentExisted[i])
            {
                structuralCommands.Add(_relationParentEntities[i], _relationParentValues[i]);
            }
        }
        for (int i = 0; i < _relationChildCount; i++)
        {
            Entity subject = _relationChildEntities[i];
            if (_relationDetachRequested[i])
            {
                if (_relationChildExisted[i])
                {
                    structuralCommands.Remove<ChildOf>(subject);
                }
                if (_relationAttachedOriginalExisted[i])
                {
                    structuralCommands.Remove<Ludots.Core.Components.AttachedLocalPose>(subject);
                }
                continue;
            }

            if (!_relationChildExisted[i])
            {
                structuralCommands.Add(subject, _relationChildValues[i]);
            }
            if (_relationAttachedStaged[i] && !_relationAttachedOriginalExisted[i])
            {
                structuralCommands.Add(subject, _relationAttachedValues[i]);
            }
            if (_relationFacingWrite[i] && !_relationFacingOriginalExisted[i])
            {
                structuralCommands.Add(subject, _relationFacingValues[i]);
            }
            if (!_relationSnapPositions[i])
            {
                continue;
            }
            if (!_relationWorldPositionExisted[i])
            {
                structuralCommands.Add(subject, _relationWorldPositionValues[i]);
            }
            if (!_relationPreviousPositionExisted[i])
            {
                structuralCommands.Add(subject, _relationPreviousPositionValues[i]);
            }
        }

        ApplyStagedNavMembership(structuralCommands);
    }

    /// <summary>挂接链唯一 mass nav 约定的提交落地：挂起摘三组件存快照，恢复回放 Agent 标记（旧 Index 不复用，绑定系统按已提交位姿重播种）。</summary>
    private void ApplyStagedNavMembership(CommandBuffer structuralCommands)
    {
        for (int i = 0; i < _relationChildCount; i++)
        {
            byte navOp = _relationNavMembershipOps[i];
            if (navOp == NavMembershipNone)
            {
                continue;
            }

            Entity subject = _relationChildEntities[i];
            if (navOp == NavMembershipSuspend)
            {
                structuralCommands.Add(subject, new Ludots.Core.MassNavigation.Runtime.SuspendedNavMembership
                {
                    Agent = _relationNavAgentValues[i],
                });
                if (_world.Has<Ludots.Core.MassNavigation.Runtime.MassNavigationAgentIndex>(subject))
                {
                    structuralCommands.Remove<Ludots.Core.MassNavigation.Runtime.MassNavigationAgentIndex>(subject);
                }

                if (_world.Has<Ludots.Core.MassNavigation.Runtime.MassNavigationAgentProfile>(subject))
                {
                    structuralCommands.Remove<Ludots.Core.MassNavigation.Runtime.MassNavigationAgentProfile>(subject);
                }

                structuralCommands.Remove<Ludots.Core.MassNavigation.Runtime.MassNavigationAgent>(subject);
            }
            else
            {
                structuralCommands.Add(
                    subject,
                    _world.Get<Ludots.Core.MassNavigation.Runtime.SuspendedNavMembership>(subject).Agent);
                structuralCommands.Remove<Ludots.Core.MassNavigation.Runtime.SuspendedNavMembership>(subject);
            }
        }
    }

    private unsafe void PrepareListenerValues()
    {
        for (int removalIndex = 0; removalIndex < _listenerRemovalCount; removalIndex++)
        {
            ref ListenerRemoval removal = ref _listenerRemovals[removalIndex];
            int listenerEntityIndex = GetOrAddExistingListenerEntity(removal.Entity);
            _listenerValues[listenerEntityIndex].RemoveByOwner(removal.OwnerEffectId);
        }

        for (int registrationIndex = 0; registrationIndex < _listenerRegistrationCount; registrationIndex++)
        {
            ref ListenerRegistration registration = ref _listenerRegistrations[registrationIndex];
            for (int setupIndex = 0; setupIndex < registration.Setup.Count; setupIndex++)
            {
                PhaseListenerScope scope = (PhaseListenerScope)registration.Setup.Scopes[setupIndex];
                Entity entity = scope == PhaseListenerScope.Target
                    ? registration.Context.Target
                    : registration.Context.Source;
                int listenerEntityIndex = FindIndex(_listenerIndex, entity);
                if (listenerEntityIndex < 0)
                {
                    if (_listenerEntityCount >= _maxListenerEntityCapacity)
                    {
                        throw new InvalidOperationException(
                            $"{CapacityExceededError}: destination=ListenerEntities, staged={_listenerEntityCount + 1}, capacity={_maxListenerEntityCapacity}.");
                    }

                    EnsureListenerEntityCapacity(_listenerEntityCount + 1);
                    listenerEntityIndex = _listenerEntityCount++;
                    _listenerEntities[listenerEntityIndex] = entity;
                    _listenerIndex!.Add(entity, listenerEntityIndex);
                    bool existed = _world.Has<EffectPhaseListenerBuffer>(entity);
                    _listenerExisted[listenerEntityIndex] = existed;
                    _listenerOriginalValues[listenerEntityIndex] = existed
                        ? _world.Get<EffectPhaseListenerBuffer>(entity)
                        : default;
                    _listenerValues[listenerEntityIndex] = _listenerOriginalValues[listenerEntityIndex];
                }

                if (!_listenerValues[listenerEntityIndex].TryAdd(
                    registration.Setup.ListenCategoryIds[setupIndex],
                    registration.Setup.ListenEffectIds[setupIndex],
                    (EffectPhaseId)registration.Setup.Phases[setupIndex],
                    scope,
                    (PhaseListenerActionFlags)registration.Setup.ActionFlags[setupIndex],
                    registration.Setup.GraphProgramIds[setupIndex],
                    registration.Setup.EventTagIds[setupIndex],
                    registration.Setup.Priorities[setupIndex],
                    registration.OwnerEffectId))
                {
                    throw new InvalidOperationException("GAS.EFFECT_TRANSACTION.ERR.ValidatedListenerCommitFailed");
                }
            }
        }

        for (int i = 0; i < _listenerEntityCount; i++)
        {
            if (!_listenerExisted[i])
            {
                _structuralCommands!.Add(_listenerEntities[i], _listenerValues[i]);
            }
        }
    }

    private int GetOrAddExistingListenerEntity(Entity entity)
    {
        int index = FindIndex(_listenerIndex, entity);
        if (index >= 0)
        {
            return index;
        }
        if (_listenerEntityCount >= _maxListenerEntityCapacity)
        {
            throw new InvalidOperationException(
                $"{CapacityExceededError}: destination=ListenerEntities, staged={_listenerEntityCount + 1}, capacity={_maxListenerEntityCapacity}.");
        }

        EnsureListenerEntityCapacity(_listenerEntityCount + 1);
        index = _listenerEntityCount++;
        _listenerEntities[index] = entity;
        _listenerIndex!.Add(entity, index);
        _listenerExisted[index] = true;
        _listenerOriginalValues[index] = _world.Get<EffectPhaseListenerBuffer>(entity);
        _listenerValues[index] = _listenerOriginalValues[index];
        return index;
    }

    private void CaptureExternalWriteCheckpoints()
    {
        if (_dirtyEntityCount > 0)
        {
            _dirtyEntityCheckpoint = _tagOps!.DirtyEntities.CaptureWriteCheckpoint();
        }
        if (_effectRequestCount > 0)
        {
            _effectRequestCheckpoint = _effectRequests!.CaptureWriteCheckpoint();
        }
        if (_spawnRequestCount > 0)
        {
            _spawnRequestCheckpoint = _spawnRequests!.CaptureWriteCheckpoint();
        }
        if (_presentationEventCount > 0)
        {
            _presentationEventCheckpoint = _presentationEvents!.Count;
        }
        if (_gameplayEventCount > 0)
        {
            _gameplayEventCheckpoint = _gameplayEventBus!.CaptureWriteCheckpoint();
        }
    }

    private void RollbackExternalWrites()
    {
        if (_gameplayEventCount > 0)
        {
            _gameplayEventBus!.RollbackWrites(in _gameplayEventCheckpoint);
        }
        if (_presentationEventCount > 0)
        {
            _presentationEvents!.RollbackWrites(_presentationEventCheckpoint);
        }
        if (_spawnRequestCount > 0)
        {
            _spawnRequests!.RollbackWrites(in _spawnRequestCheckpoint);
        }
        if (_effectRequestCount > 0)
        {
            _effectRequests!.RollbackWrites(in _effectRequestCheckpoint);
        }
        if (_dirtyEntityCount > 0)
        {
            _tagOps!.DirtyEntities.RollbackWrites(in _dirtyEntityCheckpoint);
        }
    }

    private void RollbackWorldWrites()
    {
        CommandBuffer rollbackCommands = EnsureStructuralRollbackCommands();
        for (int i = 0; i < _attributeCount; i++)
        {
            Entity entity = _attributeEntities[i];
            if (!_world.IsAlive(entity))
            {
                continue;
            }
            if (_world.Has<AttributeBuffer>(entity))
            {
                _world.Get<AttributeBuffer>(entity) = _attributeOriginalValues[i];
                RollbackHighRow(i, entity);

            }
            if (_attributeChangedMasks[i] != 0UL &&
                _attributeChangedExisted[i] &&
                _world.Has<GameplayAttributeChangedBits>(entity))
            {
                _world.Get<GameplayAttributeChangedBits>(entity) = _attributeChangedOriginalValues[i];
            }
        }
        for (int i = 0; i < _dirtyEntityCount; i++)
        {
            Entity entity = _dirtyEntities[i];
            if (_world.IsAlive(entity) && _world.Has<DirtyFlags>(entity))
            {
                _world.Get<DirtyFlags>(entity) = _dirtyOriginalValues[i];
            }
        }
        for (int i = 0; i < _tagEntityCount; i++)
        {
            Entity entity = _tagEntities[i];
            if (_world.IsAlive(entity) &&
                _world.Has<GameplayTagContainer>(entity) &&
                _world.Has<TagCountContainer>(entity) &&
                _world.Has<DirtyFlags>(entity))
            {
                _world.Get<GameplayTagContainer>(entity) = _tagOriginalValues[i];
                _world.Get<TagCountContainer>(entity) = _tagCountOriginalValues[i];
                _world.Get<DirtyFlags>(entity) = _tagDirtyOriginalValues[i];
            }
        }
        for (int i = 0; i < _activeEffectCount; i++)
        {
            Entity entity = _activeEffectEntities[i];
            if (_world.IsAlive(entity) && _world.Has<ActiveEffectContainer>(entity))
            {
                _world.Get<ActiveEffectContainer>(entity) = _activeEffectOriginalValues[i];
            }
        }
        for (int i = 0; i < _gameplayEffectCount; i++)
        {
            Entity entity = _gameplayEffectEntities[i];
            if (_world.IsAlive(entity) && _world.Has<GameplayEffect>(entity))
            {
                _world.Get<GameplayEffect>(entity) = _gameplayEffectOriginalValues[i];
            }
        }
        for (int i = 0; i < _blackboardFloatCount; i++)
        {
            RestoreComponent(_blackboardFloatEntities[i], in _blackboardFloatOriginalValues[i]);
        }
        for (int i = 0; i < _blackboardIntCount; i++)
        {
            RestoreComponent(_blackboardIntEntities[i], in _blackboardIntOriginalValues[i]);
        }
        for (int i = 0; i < _blackboardEntityCount; i++)
        {
            RestoreComponent(_blackboardEntityEntities[i], in _blackboardEntityOriginalValues[i]);
        }
        for (int i = 0; i < _cancelledEffectCount; i++)
        {
            Entity entity = _cancelledEffects[i];
            if (_world.IsAlive(entity) && _world.Has<GameplayEffect>(entity))
            {
                _world.Get<GameplayEffect>(entity).CancelRequested = _cancelledEffectOriginalValues[i];
            }
        }
        for (int i = 0; i < _listenerEntityCount; i++)
        {
            Entity entity = _listenerEntities[i];
            if (_listenerExisted[i] &&
                _world.IsAlive(entity) &&
                _world.Has<EffectPhaseListenerBuffer>(entity))
            {
                _world.Get<EffectPhaseListenerBuffer>(entity) = _listenerOriginalValues[i];
            }
        }
        for (int i = 0; i < _relationParentCount; i++)
        {
            Entity parent = _relationParentEntities[i];
            if (_relationParentExisted[i] &&
                _world.IsAlive(parent) &&
                _world.Has<ChildrenBuffer>(parent))
            {
                _world.Get<ChildrenBuffer>(parent) = _relationParentOriginalValues[i];
            }
        }
        for (int i = 0; i < _relationChildCount; i++)
        {
            Entity subject = _relationChildEntities[i];
            if (!_world.IsAlive(subject))
            {
                continue;
            }
            if (_relationDetachRequested[i])
            {
                // commit 可能已把拆边结构命令回放掉：组件在则回值，组件不在则结构回补。
                if (_relationChildExisted[i])
                {
                    if (_world.Has<ChildOf>(subject))
                    {
                        _world.Get<ChildOf>(subject) = _relationChildOriginalValues[i];
                    }
                    else
                    {
                        rollbackCommands.Add(subject, _relationChildOriginalValues[i]);
                    }
                }
                if (_relationAttachedOriginalExisted[i])
                {
                    if (_world.Has<Ludots.Core.Components.AttachedLocalPose>(subject))
                    {
                        _world.Get<Ludots.Core.Components.AttachedLocalPose>(subject) = _relationAttachedOriginalValues[i];
                    }
                    else
                    {
                        rollbackCommands.Add(subject, _relationAttachedOriginalValues[i]);
                    }
                }
            }
            else
            {
                if (_relationChildExisted[i] && _world.Has<ChildOf>(subject))
                {
                    _world.Get<ChildOf>(subject) = _relationChildOriginalValues[i];
                }
                if (_relationAttachedOriginalExisted[i] && _world.Has<Ludots.Core.Components.AttachedLocalPose>(subject))
                {
                    _world.Get<Ludots.Core.Components.AttachedLocalPose>(subject) = _relationAttachedOriginalValues[i];
                }
                if (_relationFacingOriginalExisted[i] && _world.Has<FacingDirection>(subject))
                {
                    _world.Get<FacingDirection>(subject) = _relationFacingOriginalValues[i];
                }
            }
            if (_relationSnapPositions[i])
            {
                if (_relationWorldPositionExisted[i] && _world.Has<WorldPositionCm>(subject))
                {
                    _world.Get<WorldPositionCm>(subject) = _relationWorldPositionOriginalValues[i];
                }
                if (_relationPreviousPositionExisted[i] && _world.Has<PreviousWorldPositionCm>(subject))
                {
                    _world.Get<PreviousWorldPositionCm>(subject) = _relationPreviousPositionOriginalValues[i];
                }
            }

            RestoreNavMembershipSnapshot(rollbackCommands, i, subject);
        }

        for (int i = 0; i < _attributeCount; i++)
        {
            if (_attributeChangedMasks[i] != 0UL &&
                !_attributeChangedExisted[i] &&
                _world.IsAlive(_attributeEntities[i]) &&
                _world.Has<GameplayAttributeChangedBits>(_attributeEntities[i]))
            {
                rollbackCommands.Remove<GameplayAttributeChangedBits>(_attributeEntities[i]);
            }
        }
        for (int i = 0; i < _aggregateDirtyCount; i++)
        {
            if (!_aggregateDirtyExisted[i])
            {
                _aggregateDirty!.Unmark(_aggregateDirtyEntities[i]);
            }
        }
        for (int i = 0; i < _listenerEntityCount; i++)
        {
            if (!_listenerExisted[i] &&
                _world.IsAlive(_listenerEntities[i]) &&
                _world.Has<EffectPhaseListenerBuffer>(_listenerEntities[i]))
            {
                rollbackCommands.Remove<EffectPhaseListenerBuffer>(_listenerEntities[i]);
            }
        }
        for (int i = 0; i < _relationParentCount; i++)
        {
            if (_relationParentShouldExist[i] &&
                !_relationParentExisted[i] &&
                _world.IsAlive(_relationParentEntities[i]) &&
                _world.Has<ChildrenBuffer>(_relationParentEntities[i]))
            {
                rollbackCommands.Remove<ChildrenBuffer>(_relationParentEntities[i]);
            }
        }
        for (int i = 0; i < _relationChildCount; i++)
        {
            Entity subject = _relationChildEntities[i];
            if (!_world.IsAlive(subject))
            {
                continue;
            }
            if (!_relationChildExisted[i] && !_relationDetachRequested[i] && _world.Has<ChildOf>(subject))
            {
                rollbackCommands.Remove<ChildOf>(subject);
            }
            if (!_relationAttachedOriginalExisted[i] &&
                !_relationDetachRequested[i] &&
                _relationAttachedStaged[i] &&
                _world.Has<Ludots.Core.Components.AttachedLocalPose>(subject))
            {
                rollbackCommands.Remove<Ludots.Core.Components.AttachedLocalPose>(subject);
            }
            if (!_relationFacingOriginalExisted[i] &&
                _relationFacingWrite[i] &&
                _world.Has<FacingDirection>(subject))
            {
                rollbackCommands.Remove<FacingDirection>(subject);
            }
            if (_relationSnapPositions[i] &&
                !_relationWorldPositionExisted[i] &&
                _world.Has<WorldPositionCm>(subject))
            {
                rollbackCommands.Remove<WorldPositionCm>(subject);
            }
            if (_relationSnapPositions[i] &&
                !_relationPreviousPositionExisted[i] &&
                _world.Has<PreviousWorldPositionCm>(subject))
            {
                rollbackCommands.Remove<PreviousWorldPositionCm>(subject);
            }
        }
        if (rollbackCommands.Size > 0)
        {
            rollbackCommands.Playback(_world);
        }
    }

    private void RestoreNavMembershipSnapshot(CommandBuffer rollbackCommands, int index, Entity subject)
    {
        if (_relationNavAgentOriginalExisted[index])
        {
            if (_world.Has<Ludots.Core.MassNavigation.Runtime.MassNavigationAgent>(subject))
            {
                _world.Get<Ludots.Core.MassNavigation.Runtime.MassNavigationAgent>(subject) = _relationNavAgentOriginalValues[index];
            }
            else
            {
                rollbackCommands.Add(subject, _relationNavAgentOriginalValues[index]);
            }
        }
        else if (_world.Has<Ludots.Core.MassNavigation.Runtime.MassNavigationAgent>(subject))
        {
            rollbackCommands.Remove<Ludots.Core.MassNavigation.Runtime.MassNavigationAgent>(subject);
        }

        if (_relationNavAgentIndexOriginalExisted[index])
        {
            if (_world.Has<Ludots.Core.MassNavigation.Runtime.MassNavigationAgentIndex>(subject))
            {
                _world.Get<Ludots.Core.MassNavigation.Runtime.MassNavigationAgentIndex>(subject) = _relationNavAgentIndexOriginalValues[index];
            }
            else
            {
                rollbackCommands.Add(subject, _relationNavAgentIndexOriginalValues[index]);
            }
        }
        else if (_world.Has<Ludots.Core.MassNavigation.Runtime.MassNavigationAgentIndex>(subject))
        {
            rollbackCommands.Remove<Ludots.Core.MassNavigation.Runtime.MassNavigationAgentIndex>(subject);
        }

        if (_relationNavAgentProfileOriginalExisted[index])
        {
            if (_world.Has<Ludots.Core.MassNavigation.Runtime.MassNavigationAgentProfile>(subject))
            {
                _world.Get<Ludots.Core.MassNavigation.Runtime.MassNavigationAgentProfile>(subject) = _relationNavAgentProfileOriginalValues[index];
            }
            else
            {
                rollbackCommands.Add(subject, _relationNavAgentProfileOriginalValues[index]);
            }
        }
        else if (_world.Has<Ludots.Core.MassNavigation.Runtime.MassNavigationAgentProfile>(subject))
        {
            rollbackCommands.Remove<Ludots.Core.MassNavigation.Runtime.MassNavigationAgentProfile>(subject);
        }

        if (_relationSuspendedNavOriginalExisted[index])
        {
            if (_world.Has<Ludots.Core.MassNavigation.Runtime.SuspendedNavMembership>(subject))
            {
                _world.Get<Ludots.Core.MassNavigation.Runtime.SuspendedNavMembership>(subject) = _relationSuspendedNavOriginalValues[index];
            }
            else
            {
                rollbackCommands.Add(subject, _relationSuspendedNavOriginalValues[index]);
            }
        }
        else if (_world.Has<Ludots.Core.MassNavigation.Runtime.SuspendedNavMembership>(subject))
        {
            rollbackCommands.Remove<Ludots.Core.MassNavigation.Runtime.SuspendedNavMembership>(subject);
        }
    }

    private int GetOrAddRelationParent(Entity parent)
    {
        int index = FindIndex(_relationParentIndex, parent);
        if (index >= 0)
        {
            return index;
        }
        if (_relationParentCount >= _maxRelationParentCapacity)
        {
            throw new InvalidOperationException(
                $"{CapacityExceededError}: destination=RelationParents, staged={_relationParentCount + 1}, capacity={_maxRelationParentCapacity}.");
        }

        EnsureRelationParentCapacity(_relationParentCount + 1);
        index = _relationParentCount++;
        _relationParentEntities[index] = parent;
        _relationParentIndex!.Add(parent, index);
        bool existed = _world.Has<ChildrenBuffer>(parent);
        _relationParentExisted[index] = existed;
        _relationParentShouldExist[index] = false;
        _relationParentOriginalValues[index] = existed
            ? _world.Get<ChildrenBuffer>(parent)
            : default;
        _relationParentValues[index] = _relationParentOriginalValues[index];
        _relationParentRingTotal[index] = 0;
        _relationParentRingSlotsTaken[index] = 0;
        return index;
    }

    private int GetOrAddRelationChild(Entity subject)
    {
        int index = FindIndex(_relationChildIndex, subject);
        if (index >= 0)
        {
            return index;
        }
        if (_relationChildCount >= _maxAttributeEntityCapacity)
        {
            throw new InvalidOperationException(
                $"{CapacityExceededError}: destination=RelationChildren, staged={_relationChildCount + 1}, capacity={_maxAttributeEntityCapacity}.");
        }

        EnsureRelationChildCapacity(_relationChildCount + 1);
        index = _relationChildCount++;
        _relationChildEntities[index] = subject;
        _relationChildIndex!.Add(subject, index);
        bool childOfExisted = _world.Has<ChildOf>(subject);
        _relationChildExisted[index] = childOfExisted;
        _relationChildOriginalValues[index] = childOfExisted
            ? _world.Get<ChildOf>(subject)
            : default;
        _relationChildValues[index] = _relationChildOriginalValues[index];
        bool worldPositionExisted = _world.Has<WorldPositionCm>(subject);
        _relationWorldPositionExisted[index] = worldPositionExisted;
        _relationWorldPositionOriginalValues[index] = worldPositionExisted
            ? _world.Get<WorldPositionCm>(subject)
            : default;
        _relationWorldPositionValues[index] = _relationWorldPositionOriginalValues[index];
        bool previousPositionExisted = _world.Has<PreviousWorldPositionCm>(subject);
        _relationPreviousPositionExisted[index] = previousPositionExisted;
        _relationPreviousPositionOriginalValues[index] = previousPositionExisted
            ? _world.Get<PreviousWorldPositionCm>(subject)
            : default;
        _relationPreviousPositionValues[index] = _relationPreviousPositionOriginalValues[index];
        _relationSnapPositions[index] = false;
        _relationSnapSourceEntities[index] = Entity.Null;
        bool attachedExisted = _world.Has<Ludots.Core.Components.AttachedLocalPose>(subject);
        _relationAttachedOriginalExisted[index] = attachedExisted;
        _relationAttachedOriginalValues[index] = attachedExisted
            ? _world.Get<Ludots.Core.Components.AttachedLocalPose>(subject)
            : default;
        _relationAttachedValues[index] = _relationAttachedOriginalValues[index];
        _relationAttachedStaged[index] = false;
        _relationDetachRequested[index] = false;
        _relationDetachPlacement[index] = 0;
        _relationDetachRadiusCm[index] = 0;
        bool facingExisted = _world.Has<FacingDirection>(subject);
        _relationFacingOriginalExisted[index] = facingExisted;
        _relationFacingOriginalValues[index] = facingExisted
            ? _world.Get<FacingDirection>(subject)
            : default;
        _relationFacingValues[index] = _relationFacingOriginalValues[index];
        _relationFacingWrite[index] = false;
        bool navAgentExisted = _world.Has<Ludots.Core.MassNavigation.Runtime.MassNavigationAgent>(subject);
        _relationNavAgentOriginalExisted[index] = navAgentExisted;
        _relationNavAgentOriginalValues[index] = navAgentExisted
            ? _world.Get<Ludots.Core.MassNavigation.Runtime.MassNavigationAgent>(subject)
            : default;
        bool navIndexExisted = _world.Has<Ludots.Core.MassNavigation.Runtime.MassNavigationAgentIndex>(subject);
        _relationNavAgentIndexOriginalExisted[index] = navIndexExisted;
        _relationNavAgentIndexOriginalValues[index] = navIndexExisted
            ? _world.Get<Ludots.Core.MassNavigation.Runtime.MassNavigationAgentIndex>(subject)
            : default;
        bool navProfileExisted = _world.Has<Ludots.Core.MassNavigation.Runtime.MassNavigationAgentProfile>(subject);
        _relationNavAgentProfileOriginalExisted[index] = navProfileExisted;
        _relationNavAgentProfileOriginalValues[index] = navProfileExisted
            ? _world.Get<Ludots.Core.MassNavigation.Runtime.MassNavigationAgentProfile>(subject)
            : default;
        bool suspendedNavExisted = _world.Has<Ludots.Core.MassNavigation.Runtime.SuspendedNavMembership>(subject);
        _relationSuspendedNavOriginalExisted[index] = suspendedNavExisted;
        _relationSuspendedNavOriginalValues[index] = suspendedNavExisted
            ? _world.Get<Ludots.Core.MassNavigation.Runtime.SuspendedNavMembership>(subject)
            : default;
        _relationAuthorityPendingAttached[index] = false;
        _relationAuthorityPendingHandback[index] = false;
        _relationNavMembershipOps[index] = NavMembershipNone;
        return index;
    }

    private const byte NavMembershipNone = 0;
    private const byte NavMembershipSuspend = 1;
    private const byte NavMembershipRestore = 2;

    /// <summary>
    /// 挂接链唯一 mass nav 约定的事务 staged 形态：attach stage 挂起成员身份、detach stage 恢复，
    /// 同事务正反抵消回 None（净效果无成员变化）。提交期经 _structuralCommands 落地。
    /// </summary>
    private void StageNavMembershipSuspend(int childIndex, Entity subject)
    {
        if (_relationNavMembershipOps[childIndex] == NavMembershipRestore)
        {
            _relationNavMembershipOps[childIndex] = NavMembershipNone;
            return;
        }

        if (_relationNavMembershipOps[childIndex] != NavMembershipNone ||
            !_world.Has<Ludots.Core.MassNavigation.Runtime.MassNavigationAgent>(subject))
        {
            return;
        }

        _relationNavAgentValues[childIndex] = _world.Get<Ludots.Core.MassNavigation.Runtime.MassNavigationAgent>(subject);
        _relationNavMembershipOps[childIndex] = NavMembershipSuspend;
    }

    private void StageNavMembershipRestore(int childIndex, Entity subject)
    {
        if (_relationNavMembershipOps[childIndex] == NavMembershipSuspend)
        {
            _relationNavMembershipOps[childIndex] = NavMembershipNone;
            return;
        }

        if (_relationNavMembershipOps[childIndex] != NavMembershipNone ||
            !_world.Has<Ludots.Core.MassNavigation.Runtime.SuspendedNavMembership>(subject))
        {
            return;
        }

        _relationNavMembershipOps[childIndex] = NavMembershipRestore;
    }

    private void CaptureRelationSnapSource(int index, Entity source)
    {
        _relationSnapSourceEntities[index] = source;
        bool worldPositionExisted = _world.Has<WorldPositionCm>(source);
        _relationSnapSourceWorldPositionExisted[index] = worldPositionExisted;
        _relationSnapSourceWorldPositionOriginalValues[index] = worldPositionExisted
            ? _world.Get<WorldPositionCm>(source)
            : default;
        bool previousPositionExisted = _world.Has<PreviousWorldPositionCm>(source);
        _relationSnapSourcePreviousPositionExisted[index] = previousPositionExisted;
        _relationSnapSourcePreviousPositionOriginalValues[index] = previousPositionExisted
            ? _world.Get<PreviousWorldPositionCm>(source)
            : default;
    }

    private bool TryReadRelationWorldPosition(Entity entity, out WorldPositionCm position)
    {
        int index = FindIndex(_relationChildIndex, entity);
        if (index >= 0 && _relationSnapPositions[index])
        {
            position = _relationWorldPositionValues[index];
            return true;
        }
        if (_world.Has<WorldPositionCm>(entity))
        {
            position = _world.Get<WorldPositionCm>(entity);
            return true;
        }

        position = default;
        return false;
    }

    /// <summary>
    /// 关系 staged 视图的朝向读取：同事务内 relation op 已 stage 的 FacingDirection 写优先，
    /// 否则回退世界态。与 <see cref="TryReadRelationWorldPosition"/> 同一纪律——
    /// 同事务"先改朝向再挂接"的组合必须读到 staged 朝向，不得读陈旧世界态。
    /// </summary>
    private bool TryReadRelationFacing(Entity entity, out float facingRad)
    {
        int index = FindIndex(_relationChildIndex, entity);
        if (index >= 0 && _relationFacingWrite[index])
        {
            facingRad = _relationFacingValues[index].AngleRad;
            return true;
        }
        if (_world.Has<FacingDirection>(entity))
        {
            facingRad = _world.Get<FacingDirection>(entity).AngleRad;
            return true;
        }

        facingRad = 0f;
        return false;
    }

    private bool TryReadRelationPreviousPosition(Entity entity, out PreviousWorldPositionCm position)
    {
        int index = FindIndex(_relationChildIndex, entity);
        if (index >= 0 && _relationSnapPositions[index])
        {
            position = _relationPreviousPositionValues[index];
            return true;
        }
        if (_world.Has<PreviousWorldPositionCm>(entity))
        {
            position = _world.Get<PreviousWorldPositionCm>(entity);
            return true;
        }

        position = default;
        return false;
    }

    private void RestoreComponent<T>(Entity entity, in T original)
        where T : struct
    {
        if (_world.IsAlive(entity) && _world.Has<T>(entity))
        {
            _world.Get<T>(entity) = original;
        }
    }

    private void LandStagedDestroys(int pendingDestroyCount)
    {
        // Destroy only after End(): the transaction can no longer fail or roll back.
        for (int i = 0; i < pendingDestroyCount; i++)
        {
            Entity effect = _destroyedEffects[i];
            if (_world.IsAlive(effect))
            {
                _world.Destroy(effect);
            }
        }
    }

    private void RequireActive()
    {
        if (!IsActive)
        {
            throw new InvalidOperationException(ScopeNotActiveError);
        }
    }

    private void End()
    {
        ClearIndexes();
        _attributeCount = 0;
        _dirtyEntityCount = 0;
        _effectRequestCount = 0;
        _spawnRequestCount = 0;
        _presentationEventCount = 0;
        _gameplayEventCount = 0;
        _gameplayEffectCount = 0;
        _tagEntityCount = 0;
        _activeEffectCount = 0;
        _destroyedEffectCount = 0;
        _blackboardFloatCount = 0;
        _blackboardIntCount = 0;
        _blackboardEntityCount = 0;
        _cancelledEffectCount = 0;
        _aggregateDirtyCount = 0;
        _listenerRegistrationCount = 0;
        _listenerRemovalCount = 0;
        _listenerEntityCount = 0;
        _relationParentCount = 0;
        _relationChildCount = 0;
        _relationshipLinks?.Clear();
        _gameplayEventBus = null;
        _worldCommitStarted = false;
        _externalCommitStarted = false;
        IsActive = false;
    }

    private void ResetAbortedStructuralCommands()
    {
        if (_structuralCommands is not { Size: > 0 })
        {
            return;
        }

        _structuralCommands.Dispose();
        _structuralCommands = null;
    }

    public void Dispose()
    {
        _structuralCommands?.Dispose();
        _structuralCommands = null;
        _structuralRollbackCommands?.Dispose();
        _structuralRollbackCommands = null;
    }

    private static int FindIndex(TransactionEntityIndex? index, Entity entity)
    {
        return index != null && index.TryGet(entity, out int row) ? row : -1;
    }

    private void ClearIndexes()
    {
        _attributeIndex?.Reset();
        _dirtyIndex?.Reset();
        _gameplayEffectIndex?.Reset();
        _tagIndex?.Reset();
        _activeEffectIndex?.Reset();
        _destroyedEffectIndex?.Reset();
        _blackboardFloatIndex?.Reset();
        _blackboardIntIndex?.Reset();
        _blackboardEntityIndex?.Reset();
        _cancelledEffectIndex?.Reset();
        _aggregateDirtyIndex?.Reset();
        _listenerIndex?.Reset();
        _relationParentIndex?.Reset();
        _relationChildIndex?.Reset();
        _listenerRemovalIndex?.Reset();
        _listenerRegistrationCounts?.Reset();
    }

    private static int ComputeNextCapacity(int currentCapacity, int required, int maxCapacity)
    {
        int next = currentCapacity > 0 ? currentCapacity : Math.Min(InitialLaneCapacity, maxCapacity);
        while (next < required && next < maxCapacity)
        {
            long doubled = (long)next * 2;
            next = doubled >= maxCapacity ? maxCapacity : (int)doubled;
        }

        return next;
    }

    private static TransactionEntityIndex RebuildEntityIndex(Entity[] entities, int count, int capacity)
    {
        var index = new TransactionEntityIndex(capacity);
        for (int i = 0; i < count; i++)
        {
            index.Add(entities[i], i);
        }

        return index;
    }

    private CommandBuffer EnsureStructuralCommands()
    {
        return _structuralCommands ??= new CommandBuffer(_structuralCommandCapacity);
    }

    private CommandBuffer EnsureStructuralRollbackCommands()
    {
        return _structuralRollbackCommands ??= new CommandBuffer(_structuralCommandCapacity);
    }

    private RelationshipLinkSideEffectJournal EnsureRelationshipLinks()
    {
        return _relationshipLinks ??= new RelationshipLinkSideEffectJournal(_maxAttributeEntityCapacity);
    }

    private void EnsureAttributeCapacity(int required)
    {
        if (required <= _attributeEntities.Length)
        {
            return;
        }

        int next = ComputeNextCapacity(_attributeEntities.Length, required, _maxAttributeEntityCapacity);
        Array.Resize(ref _attributeEntities, next);
        Array.Resize(ref _attributeOriginalValues, next);
        Array.Resize(ref _attributeValues, next);
        Array.Resize(ref _attributeChangedMasks, next);
        Array.Resize(ref _attributeChangedOriginalValues, next);
        Array.Resize(ref _highOriginalBase, next);
        Array.Resize(ref _highOriginalCap, next);
        Array.Resize(ref _highOriginalCurrent, next);
        Array.Resize(ref _highStagedCurrent, next);
        Array.Resize(ref _attributeChangedValues, next);
        Array.Resize(ref _attributeChangedExisted, next);
        _attributeIndex = RebuildEntityIndex(_attributeEntities, _attributeCount, next);
    }

    private void EnsureDirtyEntityCapacity(int required)
    {
        if (required <= _dirtyEntities.Length)
        {
            return;
        }

        int next = ComputeNextCapacity(_dirtyEntities.Length, required, _maxDirtyEntityCapacity);
        Array.Resize(ref _dirtyEntities, next);
        Array.Resize(ref _dirtyOriginalValues, next);
        _dirtyIndex = RebuildEntityIndex(_dirtyEntities, _dirtyEntityCount, next);
    }

    private void EnsureEffectRequestCapacity(int required)
    {
        if (required <= _stagedEffectRequests.Length)
        {
            return;
        }

        int next = ComputeNextCapacity(_stagedEffectRequests.Length, required, _maxEffectRequestCapacity);
        Array.Resize(ref _stagedEffectRequests, next);
    }

    private void EnsureSpawnRequestCapacity(int required)
    {
        if (required <= _stagedSpawnRequests.Length)
        {
            return;
        }

        int next = ComputeNextCapacity(_stagedSpawnRequests.Length, required, _maxSpawnRequestCapacity);
        Array.Resize(ref _stagedSpawnRequests, next);
    }

    private void EnsurePresentationEventCapacity(int required)
    {
        if (required <= _stagedPresentationEvents.Length)
        {
            return;
        }

        int next = ComputeNextCapacity(_stagedPresentationEvents.Length, required, _maxPresentationEventCapacity);
        Array.Resize(ref _stagedPresentationEvents, next);
    }

    private void EnsureGameplayEventCapacity(int required)
    {
        if (required <= _stagedGameplayEvents.Length)
        {
            return;
        }

        int next = ComputeNextCapacity(_stagedGameplayEvents.Length, required, _maxGameplayEventCapacity);
        Array.Resize(ref _stagedGameplayEvents, next);
    }

    private void EnsureGameplayEffectCapacity(int required)
    {
        if (required <= _gameplayEffectEntities.Length)
        {
            return;
        }

        int next = ComputeNextCapacity(_gameplayEffectEntities.Length, required, _maxAttributeEntityCapacity);
        Array.Resize(ref _gameplayEffectEntities, next);
        Array.Resize(ref _gameplayEffectOriginalValues, next);
        Array.Resize(ref _gameplayEffectValues, next);
        _gameplayEffectIndex = RebuildEntityIndex(_gameplayEffectEntities, _gameplayEffectCount, next);
    }

    private void EnsureTagEntityCapacity(int required)
    {
        if (required <= _tagEntities.Length)
        {
            return;
        }

        int next = ComputeNextCapacity(_tagEntities.Length, required, _maxAttributeEntityCapacity);
        Array.Resize(ref _tagEntities, next);
        Array.Resize(ref _tagOriginalValues, next);
        Array.Resize(ref _tagValues, next);
        Array.Resize(ref _tagCountOriginalValues, next);
        Array.Resize(ref _tagCountValues, next);
        Array.Resize(ref _tagDirtyOriginalValues, next);
        Array.Resize(ref _tagDirtyValues, next);
        _tagIndex = RebuildEntityIndex(_tagEntities, _tagEntityCount, next);
    }

    private void EnsureActiveEffectCapacity(int required)
    {
        if (required <= _activeEffectEntities.Length)
        {
            return;
        }

        int next = ComputeNextCapacity(_activeEffectEntities.Length, required, _maxAttributeEntityCapacity);
        Array.Resize(ref _activeEffectEntities, next);
        Array.Resize(ref _activeEffectOriginalValues, next);
        Array.Resize(ref _activeEffectValues, next);
        _activeEffectIndex = RebuildEntityIndex(_activeEffectEntities, _activeEffectCount, next);
    }

    private void EnsureDestroyedEffectCapacity(int required)
    {
        if (required <= _destroyedEffects.Length)
        {
            return;
        }

        int next = ComputeNextCapacity(_destroyedEffects.Length, required, _maxAttributeEntityCapacity);
        Array.Resize(ref _destroyedEffects, next);
        _destroyedEffectIndex = RebuildEntityIndex(_destroyedEffects, _destroyedEffectCount, next);
    }

    private void EnsureBlackboardFloatCapacity(int required)
    {
        if (required <= _blackboardFloatEntities.Length)
        {
            return;
        }

        int next = ComputeNextCapacity(_blackboardFloatEntities.Length, required, _maxAttributeEntityCapacity);
        Array.Resize(ref _blackboardFloatEntities, next);
        Array.Resize(ref _blackboardFloatOriginalValues, next);
        Array.Resize(ref _blackboardFloatValues, next);
        _blackboardFloatIndex = RebuildEntityIndex(_blackboardFloatEntities, _blackboardFloatCount, next);
    }

    private void EnsureBlackboardIntCapacity(int required)
    {
        if (required <= _blackboardIntEntities.Length)
        {
            return;
        }

        int next = ComputeNextCapacity(_blackboardIntEntities.Length, required, _maxAttributeEntityCapacity);
        Array.Resize(ref _blackboardIntEntities, next);
        Array.Resize(ref _blackboardIntOriginalValues, next);
        Array.Resize(ref _blackboardIntValues, next);
        _blackboardIntIndex = RebuildEntityIndex(_blackboardIntEntities, _blackboardIntCount, next);
    }

    private void EnsureBlackboardEntityCapacity(int required)
    {
        if (required <= _blackboardEntityEntities.Length)
        {
            return;
        }

        int next = ComputeNextCapacity(_blackboardEntityEntities.Length, required, _maxAttributeEntityCapacity);
        Array.Resize(ref _blackboardEntityEntities, next);
        Array.Resize(ref _blackboardEntityOriginalValues, next);
        Array.Resize(ref _blackboardEntityValues, next);
        _blackboardEntityIndex = RebuildEntityIndex(_blackboardEntityEntities, _blackboardEntityCount, next);
    }

    private void EnsureCancelledEffectCapacity(int required)
    {
        if (required <= _cancelledEffects.Length)
        {
            return;
        }

        int next = ComputeNextCapacity(_cancelledEffects.Length, required, _maxAttributeEntityCapacity);
        Array.Resize(ref _cancelledEffects, next);
        Array.Resize(ref _cancelledEffectOriginalValues, next);
        _cancelledEffectIndex = RebuildEntityIndex(_cancelledEffects, _cancelledEffectCount, next);
    }

    private void EnsureAggregateDirtyCapacity(int required)
    {
        if (required <= _aggregateDirtyEntities.Length)
        {
            return;
        }

        int next = ComputeNextCapacity(_aggregateDirtyEntities.Length, required, _maxAttributeEntityCapacity);
        Array.Resize(ref _aggregateDirtyEntities, next);
        Array.Resize(ref _aggregateDirtyExisted, next);
        _aggregateDirtyIndex = RebuildEntityIndex(_aggregateDirtyEntities, _aggregateDirtyCount, next);
    }

    private void EnsureListenerRegistrationCapacity(int required)
    {
        if (required <= _listenerRegistrations.Length)
        {
            return;
        }

        int next = ComputeNextCapacity(_listenerRegistrations.Length, required, _maxAttributeEntityCapacity);
        Array.Resize(ref _listenerRegistrations, next);
    }

    private void EnsureListenerRemovalCapacity(int required)
    {
        if (required <= _listenerRemovals.Length)
        {
            return;
        }

        int next = ComputeNextCapacity(_listenerRemovals.Length, required, _maxListenerEntityCapacity);
        Array.Resize(ref _listenerRemovals, next);
        var index = new TransactionEntityOwnerIndex(next);
        for (int i = 0; i < _listenerRemovalCount; i++)
        {
            index.Add(_listenerRemovals[i].Entity, _listenerRemovals[i].OwnerEffectId, i);
        }

        _listenerRemovalIndex = index;
    }

    private void EnsureListenerEntityCapacity(int required)
    {
        if (required <= _listenerEntities.Length)
        {
            return;
        }

        int next = ComputeNextCapacity(_listenerEntities.Length, required, _maxListenerEntityCapacity);
        Array.Resize(ref _listenerEntities, next);
        Array.Resize(ref _listenerOriginalValues, next);
        Array.Resize(ref _listenerValues, next);
        Array.Resize(ref _listenerExisted, next);
        _listenerIndex = RebuildEntityIndex(_listenerEntities, _listenerEntityCount, next);
    }

    private TransactionEntityIndex EnsureListenerRegistrationCountsCapacity(int required)
    {
        if (required <= _listenerRegistrationCountsCapacity && _listenerRegistrationCounts != null)
        {
            return _listenerRegistrationCounts;
        }

        int next = ComputeNextCapacity(_listenerRegistrationCountsCapacity, required, _maxListenerEntityCapacity);
        _listenerRegistrationCounts = new TransactionEntityIndex(next);
        _listenerRegistrationCountsCapacity = next;
        return _listenerRegistrationCounts;
    }

    private void EnsureRelationParentCapacity(int required)
    {
        if (required <= _relationParentEntities.Length)
        {
            return;
        }

        int next = ComputeNextCapacity(_relationParentEntities.Length, required, _maxRelationParentCapacity);
        Array.Resize(ref _relationParentEntities, next);
        Array.Resize(ref _relationParentOriginalValues, next);
        Array.Resize(ref _relationParentValues, next);
        Array.Resize(ref _relationParentExisted, next);
        Array.Resize(ref _relationParentShouldExist, next);
        Array.Resize(ref _relationParentRingTotal, next);
        Array.Resize(ref _relationParentRingSlotsTaken, next);
        _relationParentIndex = RebuildEntityIndex(_relationParentEntities, _relationParentCount, next);
    }

    private void EnsureRelationChildCapacity(int required)
    {
        if (required <= _relationChildEntities.Length)
        {
            return;
        }

        int next = ComputeNextCapacity(_relationChildEntities.Length, required, _maxAttributeEntityCapacity);
        Array.Resize(ref _relationChildEntities, next);
        Array.Resize(ref _relationChildOriginalValues, next);
        Array.Resize(ref _relationChildValues, next);
        Array.Resize(ref _relationChildExisted, next);
        Array.Resize(ref _relationSnapPositions, next);
        Array.Resize(ref _relationWorldPositionOriginalValues, next);
        Array.Resize(ref _relationWorldPositionValues, next);
        Array.Resize(ref _relationWorldPositionExisted, next);
        Array.Resize(ref _relationPreviousPositionOriginalValues, next);
        Array.Resize(ref _relationPreviousPositionValues, next);
        Array.Resize(ref _relationPreviousPositionExisted, next);
        Array.Resize(ref _relationSnapSourceEntities, next);
        Array.Resize(ref _relationSnapSourceWorldPositionOriginalValues, next);
        Array.Resize(ref _relationSnapSourceWorldPositionExisted, next);
        Array.Resize(ref _relationSnapSourcePreviousPositionOriginalValues, next);
        Array.Resize(ref _relationSnapSourcePreviousPositionExisted, next);
        Array.Resize(ref _relationAttachedOriginalValues, next);
        Array.Resize(ref _relationAttachedValues, next);
        Array.Resize(ref _relationAttachedOriginalExisted, next);
        Array.Resize(ref _relationAttachedStaged, next);
        Array.Resize(ref _relationDetachRequested, next);
        Array.Resize(ref _relationDetachPlacement, next);
        Array.Resize(ref _relationDetachRadiusCm, next);
        Array.Resize(ref _relationFacingWrite, next);
        Array.Resize(ref _relationFacingValues, next);
        Array.Resize(ref _relationFacingOriginalExisted, next);
        Array.Resize(ref _relationFacingOriginalValues, next);
        Array.Resize(ref _relationAuthorityPendingAttached, next);
        Array.Resize(ref _relationAuthorityPendingHandback, next);
        Array.Resize(ref _relationNavMembershipOps, next);
        Array.Resize(ref _relationNavAgentValues, next);
        Array.Resize(ref _relationNavAgentOriginalExisted, next);
        Array.Resize(ref _relationNavAgentOriginalValues, next);
        Array.Resize(ref _relationNavAgentIndexOriginalExisted, next);
        Array.Resize(ref _relationNavAgentIndexOriginalValues, next);
        Array.Resize(ref _relationNavAgentProfileOriginalExisted, next);
        Array.Resize(ref _relationNavAgentProfileOriginalValues, next);
        Array.Resize(ref _relationSuspendedNavOriginalExisted, next);
        Array.Resize(ref _relationSuspendedNavOriginalValues, next);
        _relationChildIndex = RebuildEntityIndex(_relationChildEntities, _relationChildCount, next);
    }

    private struct ListenerRegistration
    {
        public EffectContext Context;
        public EffectPhaseListenerBuffer Setup;
        public int OwnerEffectId;
    }

    private struct ListenerRemoval
    {
        public Entity Entity;
        public int OwnerEffectId;
    }
}
