using System.Collections.Generic;
using Newtonsoft.Json;

namespace PeakCompanion.Core
{
    public sealed class Vec3Dto
    {
        [JsonProperty("x")] public float X;
        [JsonProperty("y")] public float Y;
        [JsonProperty("z")] public float Z;
    }

    public sealed class AfflictionSnapshot
    {
        [JsonProperty("injury")] public float Injury;
        [JsonProperty("hunger")] public float Hunger;
        [JsonProperty("cold")] public float Cold;
        [JsonProperty("poison")] public float Poison;
        [JsonProperty("hot")] public float Hot;
        [JsonProperty("drowsy")] public float Drowsy;
        [JsonProperty("curse")] public float Curse;
        [JsonProperty("weight")] public float Weight;
        [JsonProperty("thorns")] public float Thorns;
        [JsonProperty("spores")] public float Spores;
        [JsonProperty("statusSum")] public float StatusSum;
    }

    public sealed class ItemInfoDto
    {
        [JsonProperty("itemId")] public int ItemId;
        [JsonProperty("name")] public string Name = string.Empty;
        [JsonProperty("internalName")] public string InternalName = string.Empty;
        [JsonProperty("category")] public string Category = "other";
        [JsonProperty("carryWeight")] public int CarryWeight;
        [JsonProperty("cookedAmount")] public int CookedAmount;
        [JsonProperty("cookedLabel")] public string CookedLabel = "未烹饪/生";
        [JsonProperty("usesRemaining")] public int? UsesRemaining;
        [JsonProperty("totalUses")] public int? TotalUses;
        [JsonProperty("fuel")] public float? Fuel;
        [JsonProperty("maxFuel")] public float? MaxFuel;
        [JsonProperty("durabilityPct")] public int? DurabilityPct;
        [JsonProperty("durabilityLabel")] public string DurabilityLabel = string.Empty;
        [JsonProperty("lightLit")] public bool? LightLit;
        [JsonProperty("isConsumable")] public bool IsConsumable;
        [JsonProperty("isHelpfulAid")] public bool IsHelpfulAid;
        [JsonProperty("hasHarmfulEffect")] public bool HasHarmfulEffect;
        [JsonProperty("requiresConfirmation")] public bool RequiresConfirmation;
        [JsonProperty("tags")] public List<string> Tags = new List<string>();
        [JsonProperty("effects")] public List<string> Effects = new List<string>();
        [JsonProperty("compactEffect", NullValueHandling = NullValueHandling.Ignore)] public string CompactEffect;
        [JsonIgnore] public string CompactEffectEn;
    }

    public sealed class PlayerStateDto
    {
        [JsonProperty("name")] public string Name = string.Empty;
        [JsonProperty("actorNumber")] public int ActorNumber = -1;
        [JsonProperty("altitudeMeters")] public float AltitudeMeters;
        [JsonProperty("position")] public Vec3Dto Position = new Vec3Dto();
        [JsonProperty("stamina")] public float Stamina;
        [JsonProperty("extraStamina")] public float ExtraStamina;
        [JsonProperty("totalStamina")] public float TotalStamina;
        [JsonProperty("isClimbing")] public bool IsClimbing;
        [JsonProperty("isRopeClimbing")] public bool IsRopeClimbing;
        [JsonProperty("isVineClimbing")] public bool IsVineClimbing;
        [JsonProperty("isGrounded")] public bool IsGrounded;
        [JsonProperty("isFalling")] public bool IsFalling;
        [JsonProperty("fallSeconds")] public float FallSeconds;
        [JsonProperty("isInWater")] public bool IsInWater;
        [JsonProperty("hasParachute")] public bool HasParachute;
        [JsonProperty("groundClearanceMeters")] public float? GroundClearanceMeters;
        [JsonProperty("passedOut")] public bool PassedOut;
        [JsonProperty("fullyPassedOut")] public bool FullyPassedOut;
        [JsonProperty("dead")] public bool Dead;
        [JsonProperty("zombified")] public bool Zombified;
        [JsonProperty("heldItem")] public string HeldItem = string.Empty;
        [JsonProperty("heldItemInfo")] public ItemInfoDto HeldItemInfo;
        [JsonProperty("afflictions")] public AfflictionSnapshot Afflictions = new AfflictionSnapshot();
        [JsonProperty("attachedHazards")] public List<string> AttachedHazards = new List<string>();
        [JsonProperty("collapseDiagnosis")] public CollapseDiagnosisDto CollapseDiagnosis;
    }

    public sealed class CollapseDiagnosisDto
    {
        [JsonProperty("kind")] public string Kind = "stalled"; // permanent_fatal | hazard_worsening | recovering | cooldown_pending | stalled
        [JsonProperty("deathTimer")] public float DeathTimer;
        [JsonProperty("remainingSeconds")] public float RemainingSeconds;
        [JsonProperty("hasMeaningfulTempStatuses")] public bool HasMeaningfulTempStatuses;
        [JsonProperty("permanentStatusSum")] public float PermanentStatusSum;
        [JsonProperty("tempStatusSum")] public float TempStatusSum;
        [JsonProperty("statusSumDeltaPerSec")] public float StatusSumDeltaPerSec;
        [JsonProperty("statusTrend")] public string StatusTrend = "stable";
        [JsonProperty("tempStatusDeltaPerSec")] public float TempStatusDeltaPerSec;
        [JsonProperty("tempStatusTrend")] public string TempStatusTrend = "stable";
        [JsonProperty("risingHazard")] public string RisingHazard = string.Empty;
        [JsonProperty("cooldownRemainingSeconds")] public float? CooldownRemainingSeconds;
        [JsonProperty("estimatedRecoverSeconds")] public float? EstimatedRecoverSeconds;
        [JsonProperty("hugRescuableLabels")] public string HugRescuableLabels = string.Empty;
    }

    public sealed class TeammateStateDto
    {
        [JsonProperty("name")] public string Name = string.Empty;
        [JsonProperty("actorNumber")] public int ActorNumber = -1;
        [JsonProperty("distanceMeters")] public float DistanceMeters;
        [JsonProperty("altitudeMeters")] public float AltitudeMeters;
        [JsonProperty("isClimbing")] public bool IsClimbing;
        [JsonProperty("passedOut")] public bool PassedOut;
        [JsonProperty("dead")] public bool Dead;
        [JsonProperty("isGhost")] public bool IsGhost;
        [JsonProperty("statusSum")] public float StatusSum;
        [JsonProperty("heldItem")] public string HeldItem = string.Empty;
        [JsonProperty("attachedHazards")] public List<string> AttachedHazards = new List<string>();
    }

    public sealed class MultiplayerStateDto
    {
        [JsonProperty("connected")] public bool Connected;
        [JsonProperty("inRoom")] public bool InRoom;
        [JsonProperty("actorNumber")] public int ActorNumber = -1;
        [JsonProperty("playerCount")] public int PlayerCount;
    }

    public sealed class NearbyPrankItemDto
    {
        [JsonProperty("name")] public string Name = string.Empty;
        [JsonProperty("kind")] public string Kind = "throwable";
        [JsonProperty("tier")] public string Tier = "playful";
        [JsonProperty("distanceMeters")] public float DistanceMeters;
        [JsonProperty("count", NullValueHandling = NullValueHandling.Ignore)] public int? Count;
        [JsonProperty("isSourcePile", NullValueHandling = NullValueHandling.Ignore)] public bool? IsSourcePile;
    }

    public sealed class PrankWatchDto
    {
        [JsonProperty("active")] public bool Active;
        [JsonProperty("target")] public string Target = "player";
        [JsonProperty("targetLabel")] public string TargetLabel = "玩家";
        [JsonProperty("itemPreference", NullValueHandling = NullValueHandling.Ignore)] public string ItemPreference;
        [JsonProperty("armedAtClock")] public string ArmedAtClock = string.Empty;
        [JsonProperty("armedAtMs", NullValueHandling = NullValueHandling.Ignore)] public long? ArmedAtMs;
        [JsonProperty("throwsSinceArmed", NullValueHandling = NullValueHandling.Ignore)] public int? ThrowsSinceArmed;
        [JsonProperty("targetSafe")] public bool TargetSafe;
        [JsonProperty("unsafeReason", NullValueHandling = NullValueHandling.Ignore)] public string UnsafeReason;
        [JsonProperty("opportunityReady")] public bool OpportunityReady;
        [JsonProperty("readyItems", NullValueHandling = NullValueHandling.Ignore)] public List<NearbyPrankItemDto> ReadyItems;
    }

    public sealed class CompanionStateDto
    {
        [JsonProperty("name")] public string Name = string.Empty;
        [JsonProperty("visualMode")] public string VisualMode = "placeholder";
        [JsonProperty("activeVisualMode")] public string ActiveVisualMode = "placeholder";
        [JsonProperty("moveMode")] public string MoveMode = "follow";
        [JsonProperty("expression")] public string Expression = "neutral";
        [JsonProperty("interactionState")] public string InteractionState = "hovering";
        [JsonProperty("preferredSide")] public string PreferredSide = "right";
        [JsonProperty("gripRescueArmed")] public bool GripRescueArmed;
        [JsonProperty("gripRescueUsedThisRun")] public bool GripRescueUsedThisRun;
        [JsonProperty("sacrificeReviveUsedThisRun")] public bool SacrificeReviveUsedThisRun;
        [JsonProperty("mergedWithPlayer")] public bool MergedWithPlayer;
        [JsonProperty("pendingFatalCollapse")] public bool PendingFatalCollapse;
        [JsonProperty("thermalComfortActive")] public bool ThermalComfortActive;
        [JsonProperty("thermalComfortMode")] public string ThermalComfortMode = "none";
        [JsonProperty("hugSharedItem")] public string HugSharedItem = string.Empty;
        [JsonProperty("hugRegenBoost")] public bool HugRegenBoost;
        [JsonProperty("hugRegenBoostPct")] public int HugRegenBoostPct;
        [JsonProperty("hugAssistTier")] public string HugAssistTier = "balanced";
        [JsonProperty("hasGliderReady")] public bool HasGliderReady;
        [JsonProperty("balanceProfile")] public string BalanceProfile = "solo_partner";
        [JsonProperty("mischiefMode")] public string MischiefMode = "playful";
        [JsonProperty("activeAilment")] public string ActiveAilment = "none";
        [JsonProperty("ailmentRemainingSec")] public float AilmentRemainingSec;
        [JsonProperty("prankCooldownRemainingSec")] public float PrankCooldownRemainingSec;
        [JsonProperty("nearbyPrankItems")] public List<NearbyPrankItemDto> NearbyPrankItems = new List<NearbyPrankItemDto>();
        [JsonProperty("prankWatch", NullValueHandling = NullValueHandling.Ignore)] public PrankWatchDto PrankWatch;
        [JsonProperty("helpingHandPhase", NullValueHandling = NullValueHandling.Ignore)] public string HelpingHandPhase;
        [JsonProperty("helpingHandWaitSec", NullValueHandling = NullValueHandling.Ignore)] public float? HelpingHandWaitSec;
        [JsonProperty("helpingHandEscortActive", NullValueHandling = NullValueHandling.Ignore)] public bool? HelpingHandEscortActive;
        [JsonProperty("helpingHandEscortRemainingUses", NullValueHandling = NullValueHandling.Ignore)] public int? HelpingHandEscortRemainingUses;
        [JsonProperty("helpingHandEscortRemainingSec", NullValueHandling = NullValueHandling.Ignore)] public float? HelpingHandEscortRemainingSec;
        [JsonProperty("helpingHandCooldownSec", NullValueHandling = NullValueHandling.Ignore)] public float? HelpingHandCooldownSec;
        [JsonProperty("helpingHandQuotaRemaining", NullValueHandling = NullValueHandling.Ignore)] public int? HelpingHandQuotaRemaining;
        [JsonProperty("helpingHandQuotaMax", NullValueHandling = NullValueHandling.Ignore)] public int? HelpingHandQuotaMax;
        [JsonProperty("bagItem")] public ItemInfoDto BagItem;
    }

    public sealed class GameStateSnapshot
    {
        [JsonProperty("inGame")] public bool InGame;
        [JsonProperty("inAirport")] public bool InAirport;
        [JsonProperty("inEndScreen")] public bool InEndScreen;
        [JsonProperty("endScreenReason")] public string EndScreenReason = string.Empty;
        [JsonProperty("scene")] public string Scene = string.Empty;
        [JsonProperty("segment")] public string Segment = "Unknown";
        [JsonProperty("biome")] public string Biome = "Unknown";
        [JsonProperty("ascent")] public int Ascent;
        [JsonProperty("runSeconds")] public float RunSeconds;
        [JsonProperty("multiplayer")] public MultiplayerStateDto Multiplayer = new MultiplayerStateDto();
        [JsonProperty("player")] public PlayerStateDto Player;
        [JsonProperty("teammates")] public List<TeammateStateDto> Teammates = new List<TeammateStateDto>();
        [JsonProperty("companion")] public CompanionStateDto Companion = new CompanionStateDto();
    }

    public sealed class StateEdgeEvent
    {
        [JsonProperty("edgeType")] public string EdgeType = string.Empty;
        [JsonProperty("severity")] public string Severity = "normal";
        [JsonProperty("summary")] public string Summary = string.Empty;
        [JsonProperty("data")] public Dictionary<string, object> Data = new Dictionary<string, object>();
    }

    public sealed class ScoutResultDto
    {
        [JsonProperty("pngBase64")] public string PngBase64 = string.Empty;
        [JsonProperty("width")] public int Width;
        [JsonProperty("height")] public int Height;
        [JsonProperty("cameraPos")] public Vec3Dto CameraPos = new Vec3Dto();
        [JsonProperty("lookDir")] public Vec3Dto LookDir = new Vec3Dto();
        [JsonProperty("altitudeMeters")] public float AltitudeMeters;
        [JsonProperty("viaPlayerEyes")] public bool ViaPlayerEyes;
        [JsonProperty("pulledBackMeters")] public float PulledBackMeters;
        [JsonProperty("terrainSummary")] public string TerrainSummary = string.Empty;
    }

    public sealed class TerrainLedgeDto
    {
        [JsonProperty("id", NullValueHandling = NullValueHandling.Ignore)] public string Id;
        [JsonProperty("direction")] public string Direction = string.Empty;
        [JsonProperty("horizontalMeters")] public float HorizontalMeters;
        [JsonProperty("heightGainMeters")] public float HeightGainMeters;
        [JsonProperty("slopeDeg")] public float SlopeDeg;
        [JsonProperty("hasOverhangBelow")] public bool HasOverhangBelow;
        [JsonProperty("lineOfSight")] public bool LineOfSight = true;
        [JsonProperty("hasDropGap")] public bool HasDropGap;
        [JsonProperty("difficulty")] public string Difficulty = "medium";
        [JsonProperty("safety")] public string Safety = "safe";
        [JsonProperty("nearbyHazards", NullValueHandling = NullValueHandling.Ignore)] public List<string> NearbyHazards;
        [JsonProperty("position")] public Vec3Dto Position = new Vec3Dto();
        [JsonProperty("normal", NullValueHandling = NullValueHandling.Ignore)] public Vec3Dto Normal;
    }

    public sealed class TerrainLandmarkDto
    {
        [JsonProperty("id", NullValueHandling = NullValueHandling.Ignore)] public string Id;
        [JsonProperty("kind")] public string Kind = string.Empty;
        [JsonProperty("label")] public string Label = string.Empty;
        [JsonProperty("detail")] public string Detail = string.Empty;
        [JsonProperty("direction")] public string Direction = string.Empty;
        [JsonProperty("distanceMeters")] public float DistanceMeters;
        [JsonProperty("deltaY")] public float DeltaY;
        [JsonProperty("position", NullValueHandling = NullValueHandling.Ignore)] public Vec3Dto Position;
        [JsonProperty("normal", NullValueHandling = NullValueHandling.Ignore)] public Vec3Dto Normal;
    }

    public sealed class TerrainWaypointDto
    {
        [JsonProperty("id")] public string Id = string.Empty;
        [JsonProperty("kind")] public string Kind = "ledge"; // ledge | path | rope | vine | piton | campfire | luggage
        [JsonProperty("label")] public string Label = string.Empty;
        [JsonProperty("direction")] public string Direction = string.Empty;
        [JsonProperty("rangeBand")] public string RangeBand = "中";
        [JsonProperty("elevationTrend")] public string ElevationTrend = "平齐";
        [JsonProperty("safety")] public string Safety = "safe"; // safe | caution | risky
        [JsonProperty("horizontalMeters")] public float HorizontalMeters;
        [JsonProperty("heightGainMeters")] public float HeightGainMeters;
        [JsonProperty("slopeDeg")] public float SlopeDeg;
        [JsonProperty("hasOverhangBelow")] public bool HasOverhangBelow;
        [JsonProperty("lineOfSight")] public bool LineOfSight = true;
        [JsonProperty("hasDropGap")] public bool HasDropGap;
        [JsonProperty("nearbyHazards", NullValueHandling = NullValueHandling.Ignore)] public List<string> NearbyHazards;
        [JsonProperty("position")] public Vec3Dto Position = new Vec3Dto();
        [JsonProperty("normal")] public Vec3Dto Normal = new Vec3Dto { X = 0f, Y = 1f, Z = 0f };
    }

    public sealed class TerrainScanResultDto
    {
        [JsonProperty("anchorMode")] public string AnchorMode = "player";
        [JsonProperty("anchorPos")] public Vec3Dto AnchorPos = new Vec3Dto();
        [JsonProperty("altitudeMeters")] public float AltitudeMeters;
        [JsonProperty("worldY")] public float WorldY;
        [JsonProperty("headingDeg")] public float HeadingDeg;
        [JsonProperty("groundClearanceMeters")] public float GroundClearanceMeters;
        [JsonProperty("ceilingClearanceMeters")] public float? CeilingClearanceMeters;
        [JsonProperty("gridText")] public string GridText = string.Empty;
        [JsonProperty("compactSummary")] public string CompactSummary = string.Empty;
        [JsonProperty("ledgesAbove")] public List<TerrainLedgeDto> LedgesAbove = new List<TerrainLedgeDto>();
        [JsonProperty("landmarks")] public List<TerrainLandmarkDto> Landmarks = new List<TerrainLandmarkDto>();
        [JsonProperty("waypoints")] public List<TerrainWaypointDto> Waypoints = new List<TerrainWaypointDto>();
    }

    public sealed class AliveTeammateHintDto
    {
        [JsonProperty("name")] public string Name = string.Empty;
        [JsonProperty("actorNumber")] public int ActorNumber = -1;
        [JsonProperty("distanceMeters")] public float DistanceMeters;
        [JsonProperty("altitudeMeters")] public float AltitudeMeters;
        [JsonProperty("isCarryingPlayer")] public bool IsCarryingPlayer;
    }

    public sealed class ClimbLethalRiskPayload
    {
        [JsonProperty("playerName")] public string PlayerName = string.Empty;
        [JsonProperty("biome")] public string Biome = "Unknown";
        [JsonProperty("segment")] public string Segment = "Unknown";
        [JsonProperty("ascent")] public int Ascent;
        [JsonProperty("fallDamageMultiplier")] public float FallDamageMultiplier;
        [JsonProperty("altitudeMeters")] public float AltitudeMeters;
        [JsonProperty("groundClearanceMeters")] public float GroundClearanceMeters;
        [JsonProperty("hitGround")] public bool HitGround;
        [JsonProperty("stamina")] public float Stamina;
        [JsonProperty("extraStamina")] public float ExtraStamina;
        [JsonProperty("totalStamina")] public float TotalStamina;
        [JsonProperty("isOutOfStamina")] public bool IsOutOfStamina;
        [JsonProperty("permanentStatusSum")] public float PermanentStatusSum;
        [JsonProperty("predictedFallInjury")] public float PredictedFallInjury;
        [JsonProperty("projectedPermanentSum")] public float ProjectedPermanentSum;
        [JsonProperty("estimatedFallSeconds")] public float EstimatedFallSeconds;
        [JsonProperty("estimatedImpactSpeed")] public float EstimatedImpactSpeed;
        [JsonProperty("gripRescueArmed")] public bool GripRescueArmed;
        [JsonProperty("canUseGripRescue")] public bool CanUseGripRescue;
    }

    public sealed class FatalCollapsePayload
    {
        [JsonProperty("playerName")] public string PlayerName = string.Empty;
        [JsonProperty("biome")] public string Biome = "Unknown";
        [JsonProperty("segment")] public string Segment = "Unknown";
        [JsonProperty("altitudeMeters")] public float AltitudeMeters;
        [JsonProperty("isTrueDeath")] public bool IsTrueDeath;
        [JsonProperty("triggerKind")] public string TriggerKind = "permanent_fatal";
        [JsonProperty("reason")] public string Reason = string.Empty;
        [JsonProperty("remainingSeconds")] public float RemainingSeconds;
        [JsonProperty("decisionGraceSeconds")] public float DecisionGraceSeconds;
        [JsonProperty("deathTimer")] public float DeathTimer;
        [JsonProperty("hasMeaningfulTempStatuses")] public bool HasMeaningfulTempStatuses;
        [JsonProperty("permanentStatusSum")] public float PermanentStatusSum;
        [JsonProperty("tempStatusSum")] public float TempStatusSum;
        [JsonProperty("statusSumDeltaPerSec")] public float StatusSumDeltaPerSec;
        [JsonProperty("statusTrend")] public string StatusTrend = "stable";
        [JsonProperty("tempStatusDeltaPerSec")] public float TempStatusDeltaPerSec;
        [JsonProperty("tempStatusTrend")] public string TempStatusTrend = "stable";
        [JsonProperty("estimatedRecoverSeconds")] public float? EstimatedRecoverSeconds;
        [JsonProperty("willZombify")] public bool WillZombify;
        [JsonProperty("shouldPetrify")] public bool ShouldPetrify;
        [JsonProperty("playerHoldingGiveUp")] public bool PlayerHoldingGiveUp;
        [JsonProperty("hasCheckpointFlag")] public bool HasCheckpointFlag;
        [JsonProperty("isCarried")] public bool IsCarried;
        [JsonProperty("canSacrificeRevive")] public bool CanSacrificeRevive;
        [JsonProperty("sacrificeAlreadyUsedThisRun")] public bool SacrificeAlreadyUsedThisRun;
        [JsonProperty("nearestAliveTeammateMeters")] public float? NearestAliveTeammateMeters;
        [JsonProperty("aliveTeammates")] public List<AliveTeammateHintDto> AliveTeammates = new List<AliveTeammateHintDto>();
        [JsonProperty("afflictions")] public AfflictionSnapshot Afflictions = new AfflictionSnapshot();
    }

    public sealed class CompanionReunitedPayload
    {
        [JsonProperty("biome")] public string Biome = "Unknown";
        [JsonProperty("segment")] public string Segment = "Unknown";
        [JsonProperty("altitudeMeters")] public float AltitudeMeters;
        [JsonProperty("campfireName")] public string CampfireName = string.Empty;
        [JsonProperty("summary")] public string Summary = string.Empty;
    }

    public sealed class VoiceUtterancePayload
    {
        [JsonProperty("utteranceId")] public string UtteranceId = string.Empty;
        [JsonProperty("speakerRole")] public string SpeakerRole = "teammate";
        [JsonProperty("speakerId")] public string SpeakerId = string.Empty;
        [JsonProperty("speakerName")] public string SpeakerName = string.Empty;
        [JsonProperty("distanceMeters")] public float DistanceMeters;
        [JsonProperty("durationMs")] public int DurationMs;
        [JsonProperty("transcript")] public string Transcript;
        [JsonProperty("audioWavBase64")] public string AudioWavBase64;
        [JsonProperty("sampleRate")] public int SampleRate = 16000;
        [JsonProperty("forceWake")] public bool ForceWake;
        [JsonProperty("pttSessionId", NullValueHandling = NullValueHandling.Ignore)] public string PttSessionId;
        [JsonProperty("pttSegmentIndex", NullValueHandling = NullValueHandling.Ignore)] public int? PttSegmentIndex;
        [JsonProperty("pttFinal", NullValueHandling = NullValueHandling.Ignore)] public bool? PttFinal;
    }

    public sealed class VoicePttStatePayload
    {
        [JsonProperty("sessionId")] public string SessionId = string.Empty;
        [JsonProperty("phase")] public string Phase = "start"; // start | end | cancel
        [JsonProperty("speakerRole")] public string SpeakerRole = "player";
        [JsonProperty("speakerId")] public string SpeakerId = "player:local";
        [JsonProperty("speakerName")] public string SpeakerName = "玩家";
        [JsonProperty("segmentCount", NullValueHandling = NullValueHandling.Ignore)] public int? SegmentCount;
        [JsonProperty("quickTap", NullValueHandling = NullValueHandling.Ignore)] public bool? QuickTap;
        [JsonProperty("holdMs", NullValueHandling = NullValueHandling.Ignore)] public int? HoldMs;
    }
}
