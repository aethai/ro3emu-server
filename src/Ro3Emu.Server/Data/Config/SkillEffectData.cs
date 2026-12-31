using System.Globalization;
using System.Text.Json;

namespace Ro3Emu.Server.Data.Config;

/// <summary>
/// One row of the skill templates' Lua_Config_EffectData (data/skills/Lua_Config_EffectData.json), keyed by effect id
/// (a skill show's entries are show*100 .. show*100+99). Only the damage part the server reads: the hit reaction
/// (m_kActionDamge, what LC_DamageHelper.CalcDamageHitPoint plays) and the bullet (m_kBulletData, what
/// LC_PerformEffect_Agent.SkillCreateFixTimeBullet flies).
/// </summary>
public readonly record struct SkillEffectData(JsonElement Row)
{
    /// <summary>The effect row <paramref name="id"/> of the template table, if any.</summary>
    public static SkillEffectData? Find(IReadOnlyDictionary<string, JsonElement> effects, long id) =>
        effects.TryGetValue(id.ToString(CultureInfo.InvariantCulture), out var row) ? new SkillEffectData(row) : null;

    /// <summary>LC_DamageHelper.CalcDamageHitPoint uses the first reaction in the show's range, ahead of bullet damage.</summary>
    internal static int HitPoint(IReadOnlyDictionary<string, JsonElement> effects, long scriptShow, int fallback)
    {
        int first = 0;
        for (long id = scriptShow * 100; id < scriptShow * 100 + 100; id++)
        {
            if (Find(effects, id) is not { HasDamage: true } effect) continue;
            if (effect.HasHitReaction) return (int)id;
            if (first == 0) first = (int)id;
        }
        return first != 0 ? first : fallback;
    }

    /// <summary>
    /// A heal's show point: the heal's own effect without the flinch. LC_DamageHelper.ShowHitDisplay flinches only on
    /// the point's m_kActionDamge.m_kAni (<see cref="Flinches"/>) and plays m_kGfxList / m_kAudioList whatever the
    /// damage type, so DamageType.Heal stops no flinch, and a point with no m_kAni keeps the heal's gfx and sound (pet
    /// heals Alice 2351103, Mavka 2348107, Yaogun 2356304). EffectData show * 1000 + 800 holds a heal's own effect
    /// (Heal 14007800, Sanctuary 14115800; an inferred family), else <paramref name="hitPoint"/> (the show's hit
    /// point) stays. A point with m_kAni gives way to the show's first hit reaction without one (Precise Treatment
    /// 2314108 to 2314110), else none, as the hit fallback 1000002 plays ReceivingDamage.
    /// </summary>
    public static long HealPoint(IReadOnlyDictionary<string, JsonElement> effects, long scriptShow, long hitPoint)
    {
        long own = scriptShow * 1000 + 800;
        if (Find(effects, own) is { HasHitReaction: true, Flinches: false }) return own;
        if (Find(effects, hitPoint) is not { Flinches: true }) return hitPoint;
        for (long id = scriptShow * 100; id < scriptShow * 100 + 100; id++)
            if (Find(effects, id) is { HasHitReaction: true, Flinches: false }) return id;
        return 0;
    }

    /// <summary>Whether a skill template (data/skills/skill_&lt;show&gt;.json) launches its own client effects
    /// (m_kClientPoints, played from the cast's timeline by LC_Skill_RunTimeContext.PlayClientEffect).</summary>
    public static bool HasClientPoints(JsonElement template) => template.TryGetProperty("m_kClientPoints", out _);

    /// <summary>How long a ground warning this effect holds is drawn (m_kPoint.m_kWarningRange.m_fDuration), or null with none.</summary>
    public static double? WarningSeconds(JsonElement row) => row.TryGetProperty("m_kPoint", out var point) && point.TryGetProperty("m_kWarningRange", out var warning)
        ? warning.TryGetProperty("m_fDuration", out var seconds) && seconds.TryGetDouble(out double value) ? value : 0 : null;

    private JsonElement? Warning => Row.TryGetProperty("m_kPoint", out var point) && point.ValueKind == JsonValueKind.Object
        && point.TryGetProperty("m_kWarningRange", out var warning) && warning.ValueKind == JsonValueKind.Object ? warning : null;

    private double WarningNumber(string field) => Warning is { } w && w.TryGetProperty(field, out var v) ? GameData.Number(v) ?? 0 : 0;

    /// <summary>A rectangle warning's length and width in metres (m_fLength, m_fWidth), 0 when omitted.</summary>
    public double WarningLength => WarningNumber("m_fLength");

    /// <inheritdoc cref="WarningLength"/>
    public double WarningWidth => WarningNumber("m_fWidth");

    /// <summary>The row draws a ground warning (m_kPoint.m_kWarningRange).</summary>
    public bool HasWarning => Warning != null;

    /// <summary>The warning's enum_SkillWarningRange shape (m_eShapeType; 1 circle, 2 fan, 5 ring; 0, a rectangle, when
    /// omitted, as Lua_Config_EffectData.lua's defaults).</summary>
    public int WarningShape => (int)WarningNumber("m_eShapeType");

    /// <summary>What the warning is anchored on (m_eTargetType, enum_WarningRangeTarget: 0 the caster, the default; 1 its
    /// target; 2 a position).</summary>
    public int WarningTarget => (int)WarningNumber("m_eTargetType");

    /// <summary>The warning's radius (m_fRadius), and a ring's inner and outer radius (m_fInnerRadius, m_fOuterRadius), in m.</summary>
    public float WarningRadius => (float)WarningNumber("m_fRadius");
    public float WarningInnerRadius => (float)WarningNumber("m_fInnerRadius");
    public float WarningOuterRadius => (float)WarningNumber("m_fOuterRadius");

    /// <summary>How long the warning is drawn (m_fDuration), in s.</summary>
    public double WarningDuration => WarningNumber("m_fDuration");

    /// <summary>The warning is moved off its anchor (m_kOffset), which a server-started one drops.</summary>
    public bool HasWarningOffset => Warning is { } w && w.TryGetProperty("m_kOffset", out _);

    private JsonElement? FirstGfx => Row.TryGetProperty("m_kPoint", out var point) && point.ValueKind == JsonValueKind.Object
        && point.TryGetProperty("m_kGfxList", out var list) && list.ValueKind == JsonValueKind.Array && list.GetArrayLength() > 0
        && list[0].ValueKind == JsonValueKind.Object ? list[0] : null;

    /// <summary>The prefab of the row's first effect (m_kPoint.m_kGfxList[0].m_kGfxName), or null.</summary>
    public string? GfxName => FirstGfx is { } gfx && gfx.TryGetProperty("m_kGfxName", out var name) && name.ValueKind == JsonValueKind.String
        ? name.GetString() : null;

    /// <summary>The yaw the first effect is turned by (m_kBindRotate [x, yaw, z]), 0 when it is not turned.</summary>
    public float GfxYaw => FirstGfx is { } gfx && gfx.TryGetProperty("m_kBindRotate", out var rotate)
        && rotate.ValueKind == JsonValueKind.Array && rotate.GetArrayLength() > 1 ? (float)(GameData.Number(rotate[1]) ?? 0) : 0;

    private JsonElement? MovementPoint => Row.TryGetProperty("m_kPoint", out var point) && point.ValueKind == JsonValueKind.Object
        && point.TryGetProperty("m_bMovement", out var moves) && moves.ValueKind == JsonValueKind.True ? point : null;

    /// <summary>A displacement row (m_kPoint.m_bMovement), the only kind LC_PerformEffect_Agent.SkillStartMove moves a unit by.</summary>
    public bool IsMovement => MovementPoint != null;

    /// <summary>The displacement's m_kPoint.m_iMovementTime (ms), the client's own time when a 31112 names none; 0 without one.</summary>
    public int MovementMs => MovementPoint is { } point && point.TryGetProperty("m_iMovementTime", out var ms) && ms.TryGetInt32(out int t) ? t : 0;

    /// <summary>The displacement's m_kPoint.m_fHeight (m), the rise _customizeBattleAnim adds along m_kHeightCurveName to
    /// a move that is not enum_SkillMoveType.Move3D; 0 without one.</summary>
    public float MovementHeight => MovementPoint is { } point && point.TryGetProperty("m_fHeight", out var h) && h.TryGetSingle(out float m) ? m : 0;

    private JsonElement? Damage => Row.TryGetProperty("m_kDamage", out var damage) ? damage : null;

    private JsonElement? Bullet => Damage is { ValueKind: JsonValueKind.Object } damage
        && damage.TryGetProperty("m_kBulletData", out var bullet) && bullet.ValueKind == JsonValueKind.Object ? bullet : null;

    /// <summary>The row has a damage part (a hit reaction, a bullet or both).</summary>
    public bool HasDamage => Damage != null;

    private JsonElement? HitReaction => Damage is { ValueKind: JsonValueKind.Object } damage
        && damage.TryGetProperty("m_kActionDamge", out var reaction) && reaction.ValueKind == JsonValueKind.Object ? reaction : null;

    /// <summary>The damage part plays a hit reaction (hit fx, flinch, hit sound).</summary>
    public bool HasHitReaction => HitReaction != null;

    /// <summary>
    /// The hit reaction makes the target flinch: LC_DamageHelper.ShowHitDisplay enters enum_State.Hit only when
    /// m_kActionDamge.m_kAni is set (EnterState(Hit, m_kAni)); its gfx and sound come from m_kGfxList / m_kAudioList
    /// whatever the hit's damage type.
    /// </summary>
    public bool Flinches => HitReaction is { } reaction && reaction.TryGetProperty("m_kAni", out _);

    /// <summary>The hit reaction draws something on the unit: an effect prefab (m_kGfxList) or a fresnel flash
    /// (m_kFresnelEffectData.m_iFresnelEffectId). A reaction with neither (Maximum Over Thrust's 1620402) shows nothing.</summary>
    public bool HasHitVisual => Damage is { ValueKind: JsonValueKind.Object } damage
        && damage.TryGetProperty("m_kActionDamge", out var reaction) && reaction.ValueKind == JsonValueKind.Object
        && (reaction.TryGetProperty("m_kGfxList", out var gfx) && gfx.ValueKind == JsonValueKind.Array
                && gfx.EnumerateArray().Any(g => g.ValueKind == JsonValueKind.Object && g.TryGetProperty("m_kGfxName", out var name)
                    && name.ValueKind == JsonValueKind.String && name.GetString() is { Length: > 0 })
            || reaction.TryGetProperty("m_kFresnelEffectData", out var flash) && flash.ValueKind == JsonValueKind.Object
                && flash.TryGetProperty("m_iFresnelEffectId", out var id) && id.TryGetInt64(out long value) && value > 0);

    /// <summary>The bullet's prefab name, or null when the row flies none.</summary>
    public string? BulletName => Bullet is { } bullet && bullet.TryGetProperty("m_kBulletName", out var name)
        && name.ValueKind == JsonValueKind.String && name.GetString() is { Length: > 0 } text ? text : null;

    /// <summary>The bullet's configured life time in ms (m_fBulletLifeTime), 0 when unset.</summary>
    public int BulletLifeTime => Bullet is { } bullet && bullet.TryGetProperty("m_fBulletLifeTime", out var life)
        && life.TryGetDouble(out double ms) && ms > 0 ? (int)ms : 0;
}
