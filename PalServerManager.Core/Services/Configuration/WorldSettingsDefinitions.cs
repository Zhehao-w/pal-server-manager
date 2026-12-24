using HaoHaoTianTian.PalHR.Models;

namespace HaoHaoTianTian.PalHR.Services;

public sealed partial class WorldSettingsService
{
    public static IReadOnlyList<WorldSettingDefinition> ProfileDefinitions { get; } =
    [
        N("DayTimeSpeedRate", "世界", "白天流逝速度", "数值越大，白天越短。"),
        N("NightTimeSpeedRate", "世界", "夜晚流逝速度", "数值越大，夜晚越短。"),
        C("Difficulty", "世界", "难度预设", "仅作为底层难度标识；下方自定义数值仍分别生效。", "None", "Normal", "Hard"),
        C("RandomizerType", "世界", "随机化模式", "随机化帕鲁出现区域。", "None", "Region", "All"),
        T("RandomizerSeed", "世界", "随机种子", "留空时由游戏决定。"),
        B("bIsRandomizerPalLevelRandom", "世界", "帕鲁等级随机", "随机化模式下同时随机等级。"),
        B("bHardcore", "世界", "Hardcore 模式", "启用硬核规则。"),
        B("bCharacterRecreateInHardcore", "世界", "Hardcore 角色重建", "硬核死亡后允许重建角色。"),
        I("AutoSaveSpan", "世界", "自动保存间隔（秒）", "Palworld 自动保存世界的时间间隔；不会改变管理器的手动保存与关服流程。", 10, 3600),

        N("ExpRate", "玩家", "经验倍率", "玩家与帕鲁获得经验的倍率。", 0.1, 100),
        N("PlayerDamageRateAttack", "玩家", "玩家攻击伤害倍率", "玩家造成的伤害。"),
        N("PlayerDamageRateDefense", "玩家", "玩家承伤倍率", "玩家受到的伤害。"),
        N("PlayerStomachDecreaceRate", "玩家", "玩家饥饿消耗倍率", "越高越快饥饿。"),
        N("PlayerStaminaDecreaceRate", "玩家", "玩家耐力消耗倍率", "越高消耗越快。"),
        N("PlayerAutoHPRegeneRate", "玩家", "玩家生命恢复倍率", "清醒状态生命恢复。"),
        N("PlayerAutoHpRegeneRateInSleep", "玩家", "玩家睡眠恢复倍率", "睡眠状态生命恢复。"),
        N("ItemWeightRate", "玩家", "物品重量倍率", "越低物品越轻。", 0, 20),
        N("EquipmentDurabilityDamageRate", "玩家", "装备耐久消耗倍率", "越低越耐用。", 0, 20),
        C("DeathPenalty", "玩家", "死亡惩罚", "控制死亡时掉落内容。", "None", "Item", "ItemAndEquipment", "All"),
        B("bAllowEnhanceStat_Health", "玩家", "允许强化生命", "允许分配生命属性点。"),
        B("bAllowEnhanceStat_Attack", "玩家", "允许强化攻击", "允许分配攻击属性点。"),
        B("bAllowEnhanceStat_Stamina", "玩家", "允许强化耐力", "允许分配耐力属性点。"),
        B("bAllowEnhanceStat_Weight", "玩家", "允许强化负重", "允许分配负重属性点。"),
        B("bAllowEnhanceStat_WorkSpeed", "玩家", "允许强化工作速度", "允许分配工作速度属性点。"),

        N("PalCaptureRate", "帕鲁", "捕获率倍率", "影响帕鲁捕获成功率。"),
        N("PalSpawnNumRate", "帕鲁", "帕鲁出现数量倍率", "提高会明显增加服务器负载。", 0.1, 10),
        N("PalDamageRateAttack", "帕鲁", "帕鲁攻击伤害倍率", "帕鲁造成的伤害。"),
        N("PalDamageRateDefense", "帕鲁", "帕鲁承伤倍率", "帕鲁受到的伤害。"),
        N("PalStomachDecreaceRate", "帕鲁", "帕鲁饥饿消耗倍率", "越高越快饥饿。"),
        N("PalStaminaDecreaceRate", "帕鲁", "帕鲁耐力消耗倍率", "越高消耗越快。"),
        N("PalAutoHPRegeneRate", "帕鲁", "帕鲁生命恢复倍率", "工作或战斗外恢复。"),
        N("PalAutoHpRegeneRateInSleep", "帕鲁", "帕鲁睡眠恢复倍率", "帕鲁盒内或睡眠恢复。"),
        N("PalEggDefaultHatchingTime", "帕鲁", "巨大蛋孵化小时", "0 表示立即孵化。", 0, 240),
        N("WorkSpeedRate", "帕鲁", "工作速度倍率", "世界整体工作速度。", 0.1, 20),
        N("MonsterFarmActionSpeedRate", "帕鲁", "牧场产出速度倍率", "影响牧场帕鲁行动速度。", 0.1, 20),

        N("CollectionDropRate", "掉落与资源", "采集掉落倍率", "采集资源数量。"),
        N("CollectionObjectHpRate", "掉落与资源", "采集物生命倍率", "矿石、树木等耐久。"),
        N("CollectionObjectRespawnSpeedRate", "掉落与资源", "资源刷新间隔倍率", "越低刷新越快。", 0.1, 20),
        N("EnemyDropItemRate", "掉落与资源", "敌人掉落倍率", "敌人掉落物数量。"),
        N("ItemCorruptionMultiplier", "掉落与资源", "食物腐坏倍率", "越低腐坏越慢；0 可停止腐坏。", 0, 20),
        I("SupplyDropSpan", "掉落与资源", "补给投放间隔（分钟）", "补给箱事件间隔。", 1, 10080),
        N("FishingDifficultyRate", "掉落与资源", "钓鱼难度倍率", "越高钓鱼越难。", 0.1, 1),
        I("DropItemMaxNum", "掉落与资源", "世界掉落物数量上限", "世界中同时保留的掉落物总数；设置过高会增加服务器负载。", 100, 100000),
        N("DropItemAliveMaxHours", "掉落与资源", "掉落物保留时间（小时）", "无人拾取的世界掉落物可保留的时间。", 0.1, 168),

        N("BuildObjectHpRate", "建造与据点", "建筑生命倍率", "调整所有建筑物的最大生命值。", 0.1, 20),
        N("BuildObjectDamageRate", "建造与据点", "建筑受伤倍率", "建筑受到的伤害。", 0, 20),
        N("BuildObjectDeteriorationDamageRate", "建造与据点", "建筑劣化倍率", "据点外建筑随时间损坏；0 为关闭。", 0, 20),
        I("BaseCampMaxNum", "建造与据点", "全服据点上限", "服务器可存在的据点总数。", 1, 1024),
        I("BaseCampMaxNumInGuild", "建造与据点", "每公会据点上限", "每个公会可建据点数；当前官方上限 10。", 1, 10),
        I("BaseCampWorkerMaxNum", "建造与据点", "据点工作帕鲁上限", "每个据点工作帕鲁上限；当前官方上限 50。", 1, 50),
        I("MaxBuildingLimitNum", "建造与据点", "每玩家建筑上限", "0 表示不限制。", 0, 1000000),
        B("bBuildAreaLimit", "建造与据点", "限制建造区域", "启用游戏的建造区域限制。"),
        B("bAllowGlobalPalboxExport", "跨界帕鲁终端", "允许存入跨界帕鲁终端", "允许玩家把当前世界的帕鲁保存到跨界帕鲁终端（Export）。"),
        B("bAllowGlobalPalboxImport", "跨界帕鲁终端", "允许从跨界帕鲁终端取出", "允许玩家把跨界帕鲁终端中的帕鲁载入当前世界（Import）。"),

        I("GuildPlayerMaxNum", "多人游戏", "公会人数上限", "每个公会最多玩家数。", 1, 100),
        B("bAutoResetGuildNoOnlinePlayers", "多人游戏", "无人公会自动清理", "开启后，公会持续无人登录达到设定时长时，会重置其建筑与据点帕鲁。"),
        N("AutoResetGuildTimeNoOnlinePlayers", "多人游戏", "无人公会清理等待（小时）", "仅在“无人公会自动清理”开启时生效。", 1, 87600),
        I("AutoTransferMasterThresholdDays", "多人游戏", "会长离线转移门槛（天）", "会长连续离线达到该天数后，才允许自动转移会长。", 1, 36500),
        I("AutoTransferMasterCheckIntervalSeconds", "多人游戏", "会长转移检查间隔（秒）", "游戏检查会长自动转移条件的间隔；默认 3600 秒（1 小时）。", 60, 604800),
        B("bIsPvP", "多人游戏", "PvP 模式", "启用服务器 PvP 规则。"),
        B("bEnablePlayerToPlayerDamage", "多人游戏", "玩家互相伤害", "允许玩家造成 PvP 伤害。"),
        B("bEnableFriendlyFire", "多人游戏", "友军伤害", "允许同阵营伤害。"),
        B("bEnableInvaderEnemy", "多人游戏", "据点袭击事件", "允许敌人袭击据点。"),
        B("bEnableFastTravel", "多人游戏", "允许快速旅行", "允许使用快速旅行点。"),
        B("bEnableFastTravelOnlyBaseCamp", "多人游戏", "仅据点快速旅行", "快速旅行仅限据点。"),
        B("bIsStartLocationSelectByMap", "多人游戏", "允许选择出生点", "新角色可在地图选择初始位置。"),
        B("bExistPlayerAfterLogout", "多人游戏", "离线角色留在世界", "玩家退出后角色仍存在。"),
        B("bCanPickupOtherGuildDeathPenaltyDrop", "多人游戏", "可拾取其他公会死亡掉落", "允许跨公会拾取死亡掉落。"),
        B("EnablePredatorBossPal", "多人游戏", "捕食者 Boss 帕鲁", "允许捕食者 Boss 帕鲁出现。"),
        B("bPalLost", "多人游戏", "Hardcore 死亡丢失帕鲁", "硬核死亡时丢失帕鲁。")
    ];

    public static IReadOnlyList<WorldSettingDefinition> GlobalDefinitions { get; } =
    [
        T("ServerName", "服务器", "服务器名称", "服务器列表及游戏内显示名称。", true),
        T("ServerDescription", "服务器", "服务器描述", "服务器列表中的简介。", true),
        T("ServerPassword", "服务器", "加入密码", "玩家加入服务器使用；不会写入存档 profile。", true, true),
        I("ServerPlayerMaxNum", "服务器", "最大玩家数", "服务器玩家人数上限。", 1, 128, true),
        P("CrossplayPlatforms", "服务器", "跨平台范围", "逗号分隔，例如 Steam,Xbox,PS5,Mac。"),
        B("bIsShowJoinLeftMessage", "服务器", "显示加入/离开消息", "在游戏内显示玩家加入与离开。", true),
        B("bAllowClientMod", "服务器", "允许客户端 Mod", "允许使用客户端 Mod。", true),
        B("bIsUseBackupSaveData", "服务器", "使用游戏自动备份", "启用 Palworld 自带备份存档。", true)
    ];

    private static WorldSettingDefinition N(string key, string category, string label, string description, double min = 0, double max = 20) => new(key, category, label, description, WorldSettingKind.Number, min, max, 0.1);
    private static WorldSettingDefinition I(string key, string category, string label, string description, double min, double max, bool global = false) => new(key, category, label, description, WorldSettingKind.Integer, min, max, 1, IsGlobal: global);
    private static WorldSettingDefinition B(string key, string category, string label, string description, bool global = false) => new(key, category, label, description, WorldSettingKind.Boolean, IsGlobal: global);
    private static WorldSettingDefinition C(string key, string category, string label, string description, params string[] choices) => new(key, category, label, description, WorldSettingKind.Choice, Choices: choices);
    private static WorldSettingDefinition T(string key, string category, string label, string description, bool global = false, bool secret = false) => new(key, category, label, description, WorldSettingKind.Text, IsGlobal: global, IsSecret: secret);
    private static WorldSettingDefinition P(string key, string category, string label, string description) => new(key, category, label, description, WorldSettingKind.PlatformList, IsGlobal: true);
}
