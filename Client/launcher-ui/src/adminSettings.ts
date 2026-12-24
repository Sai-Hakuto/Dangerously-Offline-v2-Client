/** Display and edit only the choices supplied by this server. Never send display labels. */
export interface AdminSetting {
  name: string; group: string; title: string; description: string;
  kind: "bool" | "enum" | "number" | "path" | "list" | "text"; location: "settings" | "server";
  default: string | null; restartRequired: boolean; required: boolean; editable: boolean; value: string | null;
  values?: string[]; min?: string; max?: string; needs?: { setting: string; enforced: boolean }[]; pending?: { value: string | null };
}
export type AdminBlocked = "in_progress" | "nothing_pending" | "stale" | "helper_unavailable" | "contract_mismatch" | "players_online" | null;

type Translate = (key: string, ...args: unknown[]) => string;
export type Drafts = Record<string, string | null>;
export const baseValue = (s: AdminSetting) => s.pending ? s.pending.value : s.value;
export const chosenValue = (s: AdminSetting, drafts: Drafts) =>
  drafts[s.name] === undefined ? baseValue(s) : drafts[s.name];

export function boolValue(s: AdminSetting, value: string | null): boolean {
  if (value === null) return s.default === "true";
  const text = value.trim().toLowerCase();
  if (s.location === "server") return text === "true";
  if (["0", "false", "off"].includes(text)) return false;
  if (["1", "true", "on"].includes(text)) return true;
  return s.values?.includes(text) ? s.default !== "true" : s.default === "true";
}

/** An explicit default written by the installer and an absent value are distinct on disk.
 * Reverting a switch must keep the earlier representation and remove the draft. */
export function writeBool(s: AdminSetting, next: boolean) {
  if (next === boolValue(s, baseValue(s))) return undefined;
  if (s.location === "server") return next ? "true" : "false";
  return next === (s.default === "true") ? null : s.values?.[0] ?? (next ? "1" : "0");
}

export function optionLabel(s: AdminSetting, raw: string, tr: Translate) {
  if (s.name === "online.missions.payout") {
    if (raw === "balanced") return tr("Баланс EDO");
    if (raw === "vanilla-like") return tr("Как в оригинале");
  }
  if (s.name === "EDO_ENGINEER_PRICING") {
    if (raw === "coins") return tr("Монеты наёмника");
    if (raw === "credits") return tr("Кредиты");
  }
  return s.name === "EDO_POWERPLAY_MERIT_RATE" ? "×" + raw : raw;
}

export function displayValue(s: AdminSetting, raw: string | null, tr: Translate) {
  if (s.kind === "bool") return boolValue(s, raw) ? tr("Включено") : tr("Выключено");
  const effective = raw ?? s.default;
  return effective === null ? tr("Не задано") : optionLabel(s, effective, tr);
}

export function settingSummary(s: AdminSetting, tr: Translate) {
  switch (s.name) {
    case "EDO_ENGINEER_PRICING": return tr("Чем оплачивать монетную часть цены улучшения.");
    case "EDO_LOCKED_MODULES": return tr("Перечислите через запятую группы модулей для свободной продажи.");
    case "EDO_MISSION_OPTIN": return tr("Названия семейств через запятую. Например, all,-MiningWing включает общий набор без крылового майнинга. Некоторые семейства нужно добавить по имени.");
    case "EDO_MERC_COINS_PER_PIRATE_MISSION": return tr("Базовая награда за подходящее задание. Ранг и вид задания влияют на итог. При 0 начисление выключено. Лимит за неделю 1 000, на счету 9 999.");
    case "online.carrierSupport.tritiumTonnes": return tr("Расход на вызов не может быть ниже цены обычного прыжка в той же системе.");
    case "online.carrierSupport.combatCover": return tr("В зоне конфликта может прийти одно союзное звено. Настройка не управляет орудиями носителя.");
    case "online.carrierSupport.maxPositionAgeSeconds": return tr("Если последние координаты старше этого срока, сервер отклонит вызов. Дождитесь обновления позиции.");
    case "online.economy.liveBoard": return tr("Станционные запасы и спрос влияют на подбор торговых заданий.");
    default: return s.description;
  }
}

export function settingContext(s: AdminSetting, tr: Translate): string | null {
  switch (s.name) {
    case "EDO_BLACKMARKET_EVERYWHERE": return tr("При отключении чёрный рынок остаётся только там, где он уже есть в данных станции. Правила носителей не меняются.");
    case "EDO_BLACKMARKET_BUY": return tr("При отключении пилот всё ещё может сдать товар на чёрном рынке, но купить контрабанду там нельзя.");
    case "EDO_CARRIER_UPKEEP": return tr("При отключении автоматического списания не будет. Платёж берётся со счёта носителя.");
    case "EDO_TECHBROKER_STORE_MODULES": return tr("Работает при заданной цене в кредитах. Без этой опции техброкер только открывает доступ к покупке.");
    case "EDO_TECHBROKER_PRICE_CREDITS": return tr("Оставьте поле пустым, чтобы сохранить обычные требования к материалам. Цена относится к одному открытию.");
    case "EDO_MASSACRE_KILLS": return tr("Меняет требования новых заказов. Очистите поле для автоматического расчёта числа целей.");
    case "online.carrierSupport.enabled": return tr("Разрешает владельцу вызвать носитель к последней известной позиции. Параметры расхода и ожидания относятся к этому вызову.");
    case "online.carrierSupport.cooldownSeconds": return tr("Например, 900 секунд — это 15 минут между вызовами поддержки.");
    case "online.economy.stateMarketEffects": return tr("Включите, чтобы состояние фракции влияло на цены, спрос и запасы станций.");
    case "online.economy.liveStates": return tr("Задаёт смену состояний фракций. Перед отключением выключите влияние миссий и распространение дефицита.");
    case "online.economy.passengerRoutes": return tr("Включите для маршрутов между пассажирскими узлами. Дальние экспедиции настраиваются отдельно.");
    case "online.director.enabled": return tr("Управляет генерацией событий. Влияние событий на станции, новости и задания включается отдельно.");
    case "online.director.news": return tr("Публикует события в местных новостях и GalNet. Для просмотра есть команда /events.");
    case "online.director.devCommands": return tr("Даёт администраторам доступ к команде /director для управления событиями.");
    case "online.director.states": return tr("Позволяет событиям менять состояния фракций. Включите также рыночные эффекты событий и живые состояния.");
    case "online.director.markets": return tr("Позволяет событиям менять спрос и запасы. У событий без рыночного эффекта эти показатели не меняются.");
    case "EDO_ENGINEER_PRICING": return tr("В обоих режимах нужны материалы и кредиты, указанные в рецепте.");
    case "EDO_ENGINEER_EASY_QUEST": return tr("Этот взнос нужен только в режиме easy.");
    case "EDO_CARRIER_NPC_TRADE": return tr("Настройки торговли с NPC. Меняйте только нужные поля через запятую.");
    case "EDO_GUARD_PROBE":
    case "EDO_AUTOPILOT_PROBE": return tr("Только с совместимой тестовой версией клиента.");
    default: return null;
  }
}

export function readOnlyHint(s: AdminSetting, tr: Translate) {
  return s.name === "EDO_GUARD_LOOKUP_RVA" || s.name === "EDO_HONK_TREE"
    ? tr("Задаётся при запуске тестового клиента. На сервере изменить нельзя.") : tr("Меняется только на сервере.");
}

export interface Explanation { literal: string; effect: string }

/** Examples accepted by GameSettingInput. These never become defaults or drafts. */
export const settingExample = new Map([
  ["EDO_TEST_DELAY_RPC", "80:200,84:100"],
  ["EDO_SHADOW_BROKER", "u70=3,records=0"],
  ["EDO_MISSION_TESTMODE", "on"],
  ["EDO_MISSION_CATALOGUE", "128666762:all"],
  ["EDO_THARGOID_ENCOUNTER_TEST", "scouts2+allies"],
  ["EDO_THARGOID_SIGNAL_TEST", "convoysaucer_unknownhuman_playerevent"],
  ["EDO_NHSS_TEST", "scouts2+allies"],
  ["EDO_THARGOID_SCENARIO_TEST", "installation:cyclops"],
  ["EDO_AX_ZONE_TEST", "1234:High"],
  ["EDO_CARRIER_NPC_TRADE", "buy=75,sell=125,visitors=4,services=480,vouchers=35"],
  ["EDO_TW_WAR", "here:Invasion/Burning"],
  ["EDO_TW_HUNTING", "Sol,Achenar"],
  ["EDO_TW_ESCALATION", "Sol,Achenar"],
  ["EDO_STATION_STATE_TEST", "123:222:UnderAttack"],
  ["EDO_OPERATIONS", "on"],
]);

export function settingOptions(s: AdminSetting, tr: Translate): Explanation[] {
  const options: Explanation[] = [];
  const add = (literals: string, effect: string) => {
    const codes = literals.split(" ").filter(v => s.kind === "text" || s.values?.includes(v));
    if (codes.length) options.push({ literal: codes.join(" / "), effect });
  };
  switch (s.name) {
    case "EDO_ENGINEER_PRICING":
      add("coins", tr("За каждую попытку тратятся монеты наёмника. Их дают за боевые задания, в том числе за охоту на пиратов. ARX не списываются."));
      add("credits", tr("Вместо каждой монеты к цене прибавляется 1 000 000 кр. За 10 монет доплата составит 10 000 000 кр."));
      break;
    case "EDO_ENGINEER_ACCESS":
      add("faithful", tr("У каждого инженера свои условия знакомства, приглашения и открытия."));
      add("easy", tr("После приглашения достаточно одного простого взноса в мастерской."));
      add("missions", tr("Сдайте нужное число миссий подходящего инженеру типа."));
      add("progression", tr("Используется только импортированный или заработанный доступ."));
      add("simplified", tr("Инженеры доступны с 1-го ранга. Улучшения повышают ранг."));
      add("open", tr("Все инженеры сразу доступны с выбранного ранга."));
      break;
    case "EDO_ONFOOT_ENGINEER_ACCESS":
      add("same", tr("Как у корабельных инженеров: действует настройка «Доступ к инженерам»."));
      add("faithful", tr("У каждого инженера свои условия знакомства, приглашения и открытия."));
      add("open", tr("Все 13 пеших инженеров открыты сразу. Сохранённый прогресс не меняется."));
      break;
    case "EDO_ENGINEER_EASY_QUEST":
      add("credits", tr("Внести 100 кредитов."));
      add("commodity", tr("Передать один пищевой картридж."));
      break;
    case "EDO_POWERPLAY_MERIT_RATE":
      for (const v of s.values ?? []) if (Number(v) > 0 && Number.isFinite(Number(v)))
        add(v, v === "1" ? tr("Без надбавки. Награда в 100 заслуг остаётся равной 100.") : tr("За базовые 100 заслуг начислится {0}. Результат округляется до целого, минимум одна заслуга.", Math.max(1, Math.round(Number(v) * 100))));
      break;
    case "EDO_POWERPLAY_CONTACT":
      add("on", tr("Получение и сдача у контакта Powerplay доступны."));
      add("probe", tr("Контакт только записывает запросы в журнал. Груз и прогресс не меняются."));
      break;
    case "EDO_LOG_PACKETS":
      add("full", tr("Журнал каждой посылки. Без этого значения записываются только сводки."));
      break;
    case "EDO_LOCKED_MODULES":
      add("all", tr("Включить mk2 и powerplay. Для variants нужна отдельная запись."));
      add("mk2", tr("Предлагать Mk II на крупных станциях с верфью и площадкой L."));
      add("powerplay", tr("Продавать модули Powerplay без ранга и присяги."));
      add("variants", tr("Добавить скрытые варианты двигателей Enhanced Performance."));
      break;
    case "EDO_MISSION_WOUNDED_WORDING":
      add("wounded", tr("Эвакуация раненых в спасательных капсулах."));
      add("refugee", tr("Эвакуация беженцев в пассажирских каютах."));
      break;
    case "EDO_MISSION_TESTMODE":
      add("0", tr("Обычные условия новых миссий."));
      add("on", tr("Уменьшить объёмы и выбирать близкие цели для новых заданий."));
      add("expiry", tr("Сократить сроки до 10 минут, для пассажиров до 30 минут."));
      add("here", tr("По возможности выбрать цели в этой системе."));
      add("ax-cyclops ax-basilisk ax-medusa ax-hydra", tr("Назначить перехватчиков выбранного типа целями новых заданий Massacre."));
      break;
    case "EDO_AX_ZONE_MODE":
      add("tiers", tr("Состав волн и подкреплений зависит от сложности. Есть счёт и завершение боя."));
      add("prototype", tr("Прежняя зона со сценарием боя и подсчётом очков."));
      add("off", tr("Прежняя зона без серверного сценария."));
      break;
    case "EDO_DISCOVERY_MODE":
      add("fresh", tr("Открытия зависят от личного прогресса пилота."));
      add("known", tr("Считать известные серверу тела уже открытыми."));
      break;
    case "EDO_HONK_REVEAL":
      add("off", tr("Обычное сканирование без дополнительного открытия тел."));
      add("dss", tr("При увеличенном радиусе зондов DSS обзорный скан засчитывает подтверждённые тела. Сигналы остаются скрыты."));
      break;
    case "EDO_UNKEYED_SURFACE":
      add("off", tr("Оставить исходное размещение объектов."));
      add("hide", tr("Скрыть наземные объекты. Орбитальные станции остаются."));
      add("remap", tr("После полного сканирования разместить объекты на подходящих телах и сохранить результат для всех."));
      break;
    case "EDO_UNKEYED_STATIONS":
      add("star", tr("Оставить станции у звезды прибытия."));
      add("planet", tr("После полного сканирования выбрать орбиты планет. Если подходящей нет, станция остаётся у звезды."));
      break;
    case "EDO_COLONISATION_HUB":
      add("megaship", tr("Маяк вызывает колонизационный мегакорабль."));
      add("depot", tr("Вместо мегакорабля использовать орбитальный склад строительства."));
      break;
    case "EDO_HONK_TREE":
      add("off", tr("Не запрашивать дерево тел у клиента."));
      add("report", tr("Клиент передаёт серверу структуру системы."));
      add("refresh", tr("После сканирования клиент также обновляет открытия без повторного входа."));
      break;
    case "EDO_FACTION_WARS":
      add("0", tr("Не запускать поэтапные войны фракций."));
      add("1", tr("Войны идут в системах с активной фоновой симуляцией."));
      add("2", tr("Включить также войны в непосещаемых системах."));
      break;
    case "online.missions.payout":
      add("balanced", tr("Действующие расценки EDO. Дополнительные надбавки регулируются отдельно."));
      add("vanilla-like", tr("Оценка по записям оригинальной игры. Без дополнительных надбавок EDO за дальность, срок, риск и ранг. Принятые задания сохраняют цену."));
      break;
    case "online.missions.logic":
      add("off", tr("Оставить исходную подборку миссий."));
      add("diversity", tr("Ограничить повторы по типу, цели, товару и фракции. Учитывать долю местных миссий."));
      break;
    case "EDO_RANK_POLICY": add("off 0 false", tr("Отключить рост рангов.")); break;
    case "EDO_COMMUNITY_GOALS": add("off 0 false disabled", tr("Отключить цели сообщества.")); break;
    case "EDO_GALAXY_PACK": add("off 0 false", tr("Отключить хранилище пакетов галактики.")); break;
    case "EDO_NPC_CARRIERS":
      add("on", tr("Построить маршруты по данным пакета."));
      add("off", tr("Отключить маршруты носителей NPC."));
      break;
    case "EDO_CARRIER_NPC_TRADE":
      add("on 1 true", tr("Торговля с NPC по обычным правилам."));
      add("off 0 false", tr("Отключить торговлю носителя с NPC."));
      add("buy sell", tr("Доля медианной цены в процентах. Покупка 1–99, продажа 101–1 000."));
      add("visitors", tr("В среднем 0–20 посетителей в час на отдел."));
      add("services vouchers", tr("За сутки до 5 000 посетителей служб и до 500 посетителей пункта погашения ваучеров при обычной населённости."));
      break;
  }
  return options;
}

export function adminAvailability(view: { blocked: AdminBlocked; helperAvailable: boolean; contractMatches: boolean }) {
  if (view.blocked === "in_progress" || view.blocked === "stale") return view.blocked;
  if (!view.helperAvailable) return "helper_unavailable";
  if (!view.contractMatches) return "contract_mismatch";
  return view.blocked;
}

export function invalidDraft(s: AdminSetting, drafts: Drafts, byName: Map<string, AdminSetting>, tr: Translate): string | null {
  const draft = drafts[s.name];
  if (draft !== undefined && s.kind === "number" && draft !== null && s.min !== undefined && s.max !== undefined
        && /^[0-9]+$/.test(s.min) && /^[0-9]+$/.test(s.max)) {
    const trimmed = draft.trim();
    if (!/^[0-9]+$/.test(trimmed) || BigInt(trimmed) < BigInt(s.min) || BigInt(trimmed) > BigInt(s.max))
      return tr("Целое число от {0} до {1}", s.min, s.max);
  }
  if (s.kind === "bool" && boolValue(s, chosenValue(s, drafts))) {
    for (const need of s.needs ?? []) {
      const dep = byName.get(need.setting);
      if (need.enforced && dep && (draft !== undefined || drafts[need.setting] !== undefined) && !boolValue(dep, chosenValue(dep, drafts)))
        return tr("Сначала включите {0} или включите обе настройки вместе.", dep.title);
    }
  }
  return null;
}
