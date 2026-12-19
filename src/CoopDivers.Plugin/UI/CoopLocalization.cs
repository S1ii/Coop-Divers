using System;
using System.Collections.Generic;
using DR.Save;
using UnityEngine;

namespace CoopDivers.Plugin.UI;

/// <summary>
/// Complete 14-language localization table matching every official DR.Save.Languages entry in Dave the Diver:
/// English, Russian, Korean, Japanese, Simplified Chinese, Traditional Chinese, French, Italian,
/// German, Spanish, Portuguese, Turkish, Polish, and Thai.
/// </summary>
public static class CoopLocalization
{
    private const int LangCount = 14;

    private static int GetLangIndex(Languages lang) => lang switch
    {
        Languages.English => 0,
        Languages.Russian => 1,
        Languages.Korean => 2,
        Languages.Japanese => 3,
        Languages.Chinese => 4,
        Languages.ChineseTraditional => 5,
        Languages.French => 6,
        Languages.Italian => 7,
        Languages.German => 8,
        Languages.Spanish => 9,
        Languages.Portuguese => 10,
        Languages.Turkish => 11,
        Languages.Polish => 12,
        Languages.Thai => 13,
        _ => 0
    };

    public static Languages CurrentLanguage
    {
        get
        {
            try
            {
                if (Singleton<SaveSystem>.hasInstance && Singleton<SaveSystem>.Instance.UserOptionManager != null)
                {
                    var lang = Singleton<SaveSystem>.Instance.UserOptionManager.CurrentLanguage;
                    if (lang != Languages.Unknown) return lang;
                }
            }
            catch { }

            return Application.systemLanguage switch
            {
                SystemLanguage.Russian => Languages.Russian,
                SystemLanguage.Korean => Languages.Korean,
                SystemLanguage.Japanese => Languages.Japanese,
                SystemLanguage.ChineseSimplified or SystemLanguage.Chinese => Languages.Chinese,
                SystemLanguage.ChineseTraditional => Languages.ChineseTraditional,
                SystemLanguage.French => Languages.French,
                SystemLanguage.Italian => Languages.Italian,
                SystemLanguage.German => Languages.German,
                SystemLanguage.Spanish => Languages.Spanish,
                SystemLanguage.Portuguese => Languages.Portuguese,
                SystemLanguage.Turkish => Languages.Turkish,
                SystemLanguage.Polish => Languages.Polish,
                SystemLanguage.Thai => Languages.Thai,
                _ => Languages.English
            };
        }
    }

    // Order in each array:
    // [0] EN, [1] RU, [2] KO, [3] JA, [4] ZH-CN, [5] ZH-TW, [6] FR, [7] IT, [8] DE, [9] ES, [10] PT, [11] TR, [12] PL, [13] TH
    private static readonly Dictionary<string, string[]> Table = new(StringComparer.Ordinal)
    {
        ["Co-op"] = new[]
        {
            "Co-op", "Кооператив", "협동 플레이", "協力プレイ", "多人合作", "多人合作",
            "Coop", "Co-op", "Koop", "Cooperativo", "Cooperativo", "Eşli Oyun", "Kooperacja", "เล่นร่วมกัน"
        },
        ["CO-OP DIVERS"] = new[]
        {
            "CO-OP DIVERS", "КООПЕРАТИВ", "협동 다이버", "協力ダイバー", "多人潜水", "多人潛水",
            "COOP DIVERS", "CO-OP DIVERS", "KOOP-TAUCHER", "COOP DIVERS", "COOP DIVERS", "EŞLİ DALIŞ", "KOOPERACJA", "ดำน้ำร่วมกัน"
        },
        ["PARTY"] = new[]
        {
            "PARTY", "ОТРЯД", "파티", "パーティ", "小队", "小隊",
            "GROUPE", "GRUPPO", "GRUPPE", "GRUPO", "GRUPO", "TAKIM", "DRUŻYNA", "ปาร์ตี้"
        },
        ["Lobby"] = new[]
        {
            "Lobby", "Лобби", "로비", "ロビー", "大厅", "大廳",
            "Salon", "Lobby", "Lobby", "Sala", "Lobby", "Lobi", "Lobby", "ล็อบบี้"
        },
        ["Chat"] = new[]
        {
            "Chat", "Чат", "채팅", "チャット", "聊天", "聊天",
            "Chat", "Chat", "Chat", "Chat", "Chat", "Sohbet", "Czat", "แชท"
        },
        ["Diagnostics"] = new[]
        {
            "Diagnostics", "Диагностика", "진단", "診断", "诊断", "診斷",
            "Diagnostic", "Diagnostica", "Diagnose", "Diagnóstico", "Diagnóstico", "Tanılama", "Diagnostyka", "การวินิจฉัย"
        },
        ["Status:"] = new[]
        {
            "Status:", "Статус:", "상태:", "状態:", "状态:", "狀態:",
            "Statut :", "Stato:", "Status:", "Estado:", "Status:", "Durum:", "Status:", "สถานะ:"
        },
        ["Role:"] = new[]
        {
            "Role:", "Роль:", "역할:", "役割:", "身份:", "身分:",
            "Rôle :", "Ruolo:", "Rolle:", "Rol:", "Função:", "Rol:", "Rola:", "บทบาท:"
        },
        ["Diver Name:"] = new[]
        {
            "Diver Name:", "Имя дайвера:", "다이버 이름:", "ダイバー名:", "潜水员名称:", "潛水員名稱:",
            "Nom du plongeur :", "Nome sub:", "Tauchername:", "Nombre:", "Nome do mergulhador:", "Dalgıç Adı:", "Imię nurka:", "ชื่อนักดำน้ำ:"
        },
        ["Steam Lobby (No Port Forwarding)"] = new[]
        {
            "Steam Lobby (No Port Forwarding)", "Steam Лобби (без проброса портов)", "Steam 로비 (포트포워딩 불필요)", "Steam ロビー（ポート開放不要）", "Steam 大厅（无需端口转发）", "Steam 大廳（無需連接埠轉發）",
            "Salon Steam (sans ouverture de port)", "Lobby Steam (senza port forwarding)", "Steam-Lobby (ohne Portfreigabe)", "Sala Steam (sin abrir puertos)", "Lobby Steam (sem abrir portas)", "Steam Lobisi (Port Gerekmez)", "Lobby Steam (bez przekierowania portów)", "ล็อบบี้ Steam (ไม่ต้องเปิดพอร์ต)"
        },
        ["Steam Lobby (Recommended)"] = new[]
        {
            "Steam Lobby (Recommended)", "Steam Лобби (рекомендуется)", "Steam 로비 (추천)", "Steam ロビー（推奨）", "Steam 大厅（推荐）", "Steam 大廳（推薦）",
            "Salon Steam (recommandé)", "Lobby Steam (consigliato)", "Steam-Lobby (Empfohlen)", "Sala Steam (recomendado)", "Lobby Steam (recomendado)", "Steam Lobisi (Önerilen)", "Lobby Steam (zalecane)", "ล็อบบี้ Steam (แนะนำ)"
        },
        ["Steam Unavailable — Use Direct UDP"] = new[]
        {
            "Steam Unavailable — Use Direct UDP", "Steam недоступен — используйте Direct UDP", "Steam 사용 불가 — 직접 UDP 연결 사용", "Steam利用不可 — 直接UDPを使用", "Steam 不可用 — 请使用直连 UDP", "Steam 不可用 — 請使用直連 UDP",
            "Steam indisponible — Utilisez UDP direct", "Steam non disponibile — Usa UDP diretto", "Steam nicht verfügbar — Direkt-UDP nutzen", "Steam no disponible — Usa UDP directo", "Steam indisponível — Use UDP direto", "Steam Kullanılamıyor — Doğrudan UDP Kullan", "Steam niedostępny — użyj bezpośredniego UDP", "Steam ไม่พร้อมใช้งาน — ใช้ UDP โดยตรง"
        },
        ["Host Steam (Friends)"] = new[]
        {
            "Host Steam (Friends)", "Создать (Друзья)", "방 만들기 (친구)", "ホスト作成 (フレンド)", "创建房间 (好友)", "建立房間 (好友)",
            "Héberger (Amis)", "Ospita (Amici)", "Hosten (Freunde)", "Crear (Amigos)", "Criar (Amigos)", "Kur (Arkadaşlar)", "Utwórz (Znajomi)", "สร้างห้อง (เพื่อน)"
        },
        ["Host Steam (Public)"] = new[]
        {
            "Host Steam (Public)", "Создать (Открытое)", "방 만들기 (공개)", "ホスト作成 (公開)", "创建房间 (公开)", "建立房間 (公開)",
            "Héberger (Public)", "Ospita (Pubblico)", "Hosten (Öffentlich)", "Crear (Pública)", "Criar (Público)", "Kur (Herkese Açık)", "Utwórz (Publiczne)", "สร้างห้อง (สาธารณะ)"
        },
        ["Steam Lobby ID..."] = new[]
        {
            "Steam Lobby ID...", "ID лобби Steam...", "Steam 로비 ID...", "Steam ロビー ID...", "Steam 大厅 ID...", "Steam 大廳 ID...",
            "ID du salon Steam...", "ID Lobby Steam...", "Steam-Lobby-ID...", "ID de sala Steam...", "ID do Lobby Steam...", "Steam Lobi Kimliği...", "ID lobby Steam...", "ID ล็อบบี้ Steam..."
        },
        ["Join"] = new[]
        {
            "Join", "Войти", "참가", "参加", "加入", "加入",
            "Rejoindre", "Unisciti", "Beitreten", "Unirse", "Entrar", "Katıl", "Dołącz", "เข้าร่วม"
        },
        ["Direct UDP / LAN"] = new[]
        {
            "Direct UDP / LAN", "Прямое подключение UDP / LAN", "직접 연결 UDP / LAN", "直接接続 UDP / LAN", "直连 UDP / 局域网", "直連 UDP / 區域網路",
            "Connexion directe UDP / LAN", "Connessione diretta UDP / LAN", "Direktverbindung UDP / LAN", "Conexión directa UDP / LAN", "Conexão direta UDP / LAN", "Doğrudan UDP / LAN", "Bezpośrednie UDP / LAN", "เชื่อมต่อตรง UDP / LAN"
        },
        ["Host UDP"] = new[]
        {
            "Host UDP", "Создать UDP", "UDP 호스트", "UDP ホスト", "创建 UDP", "建立 UDP",
            "Héberger UDP", "Ospita UDP", "UDP hosten", "Crear UDP", "Criar UDP", "UDP Kur", "Hostuj UDP", "สร้าง UDP"
        },
        ["Join UDP"] = new[]
        {
            "Join UDP", "Подключиться UDP", "UDP 참가", "UDP 参加", "加入 UDP", "加入 UDP",
            "Rejoindre UDP", "Unisciti UDP", "UDP beitreten", "Unirse UDP", "Entrar UDP", "UDP Katıl", "Dołącz UDP", "เข้าร่วม UDP"
        },
        ["Invite Steam Friend"] = new[]
        {
            "Invite Steam Friend", "Пригласить друга Steam", "Steam 친구 초대", "Steam フレンド招待", "邀请 Steam 好友", "邀請 Steam 好友",
            "Inviter un ami Steam", "Invita amico Steam", "Steam-Freund einladen", "Invitar amigo Steam", "Convidar amigo Steam", "Steam Arkadaşı Davet Et", "Zaproś znajomego Steam", "เชิญเพื่อน Steam"
        },
        ["Copy Lobby ID"] = new[]
        {
            "Copy Lobby ID", "Копировать ID", "로비 ID 복사", "ロビーIDコピー", "复制大厅 ID", "複製大廳 ID",
            "Copier l'ID", "Copia ID Lobby", "Lobby-ID kopieren", "Copiar ID", "Copiar ID", "Lobi ID Kopyala", "Kopiuj ID", "คัดลอก ID"
        },
        ["Players"] = new[]
        {
            "Players", "Игроки", "플레이어", "プレイヤー", "玩家", "玩家",
            "Joueurs", "Giocatori", "Spieler", "Jugadores", "Jogadores", "Oyuncular", "Gracze", "ผู้เล่น"
        },
        ["HOST"] = new[]
        {
            "HOST", "ХОСТ", "호스트", "ホスト", "房主", "房主",
            "HÔTE", "HOST", "HOST", "ANFITRIÓN", "HOST", "SUNUCU", "HOST", "โฮสต์"
        },
        ["READY"] = new[]
        {
            "READY", "ГОТОВ", "준비", "準備完了", "就绪", "就緒",
            "PRÊT", "PRONTO", "BEREIT", "LISTO", "PRONTO", "HAZIR", "GOTÓW", "พร้อม"
        },
        ["WAIT"] = new[]
        {
            "WAIT", "ЖДЁТ", "대기", "待機中", "等待", "等待",
            "ATTENTE", "ATTESA", "WARTET", "ESPERA", "AGUARDA", "BEKLİYOR", "CZEKA", "รอ"
        },
        ["SAVE"] = new[]
        {
            "SAVE", "СЕЙВ", "저장됨", "セーブ済", "已同步", "已同步",
            "SAUV.", "SALV.", "GESPEICH.", "GUARD.", "SALVO", "KAYIT", "ZAPIS", "เซฟแล้ว"
        },
        ["Continue"] = new[]
        {
            "Continue", "Продолжить", "이어하기", "つづきから", "继续游戏", "繼續遊戲",
            "Continuer", "Continua", "Fortfahren", "Continuar", "Continuar", "Devam Et", "Kontynuuj", "เล่นต่อ"
        },
        ["New Game"] = new[]
        {
            "New Game", "Новая игра", "새 게임", "はじめから", "新游戏", "新遊戲",
            "Nouvelle partie", "Nuova partita", "Neues Spiel", "Nueva partida", "Novo jogo", "Yeni Oyun", "Nowa gra", "เกมใหม่"
        },
        ["Load"] = new[]
        {
            "Load", "Загрузить", "불러오기", "ロード", "读取存档", "讀取存檔",
            "Charger", "Carica", "Laden", "Cargar", "Carregar", "Yükle", "Wczytaj", "โหลดเกม"
        },
        ["Sync Save to Clients"] = new[]
        {
            "Sync Save to Clients", "Синхр. сейв клиентам", "클라이언트에 저장 동기화", "セーブを全員に同期", "同步存档给队友", "同步存檔給隊友",
            "Sync. sauvegarde", "Sincronizza salvataggio", "Spielstand sync.", "Sincronizar partida", "Sincronizar save", "Kaydı Eşitle", "Synchronizuj zapis", "ซิงค์เซฟให้ทุกคน"
        },
        ["Pause World"] = new[]
        {
            "Pause World", "Пауза мира", "월드 일시정지", "ワールド一時停止", "暂停世界", "暫停世界",
            "Mettre en pause", "Pausa mondo", "Welt pausieren", "Pausar mundo", "Pausar mundo", "Dünyayı Duraklat", "Wstrzymaj świat", "หยุดเวลาโลก"
        },
        ["Resume World"] = new[]
        {
            "Resume World", "Снять паузу", "월드 재개", "ワールド再開", "继续世界", "繼續世界",
            "Reprendre", "Riprendi mondo", "Welt fortsetzen", "Reanudar mundo", "Retomar mundo", "Dünyayı Sürdür", "Wznów świat", "เล่นต่อ"
        },
        ["Boss HP Scale:"] = new[]
        {
            "Boss HP Scale:", "HP боссов:", "보스 HP 배율:", "ボスHP倍率:", "Boss 血量倍率:", "Boss 血量倍率:",
            "PV des boss :", "PV Boss:", "Boss-LP:", "Vida de jefes:", "HP de chefes:", "Boss Canı:", "HP bossów:", "พลังชีวิตบอส:"
        },
        ["extra player"] = new[]
        {
            "extra player", "игрок", "추가 인원", "追加プレイヤー", "每多1人", "每多1人",
            "joueur suppl.", "giocatore extra", "Extra-Spieler", "jugador extra", "jogador extra", "ekstra oyuncu", "dodatkowy gracz", "ผู้เล่นเพิ่ม"
        },
        ["Cycle"] = new[]
        {
            "Cycle", "Изменить", "변경", "切替", "切换", "切換",
            "Changer", "Cambia", "Wechseln", "Cambiar", "Alterar", "Değiştir", "Zmień", "เปลี่ยน"
        },
        ["Set Ready"] = new[]
        {
            "Set Ready", "Готов к погружению!", "준비 완료!", "準備完了にする", "准备就绪！", "準備就緒！",
            "Prêt à plonger !", "Pronto!", "Bereit!", "¡Listo!", "Pronto!", "Hazır!", "Gotowy!", "พร้อมดำน้ำ!"
        },
        ["Set Not Ready"] = new[]
        {
            "Set Not Ready", "Отменить готовность", "준비 취소", "準備解除", "取消准备", "取消準備",
            "Annuler prêt", "Non pronto", "Nicht bereit", "Cancelar listo", "Cancelar pronto", "Hazır Değil", "Anuluj gotowość", "ยกเลิกพร้อม"
        },
        ["Waiting for Host to launch the game..."] = new[]
        {
            "Waiting for Host to launch the game...", "Ожидание запуска игры от Хоста...", "호스트가 게임을 시작하길 기다리는 중...", "ホストのゲーム開始を待機中...", "等待房主开始游戏...", "等待房主開始遊戲...",
            "En attente du lancement par l'hôte...", "In attesa che l'host avvii la partita...", "Warte darauf, dass der Host startet...", "Esperando a que el anfitrión inicie...", "Aguardando o host iniciar o jogo...", "Sunucunun oyunu başlatması bekleniyor...", "Oczekiwanie na uruchomienie gry przez hosta...", "รอโฮสต์เริ่มเกม..."
        },
        ["Disconnect / Leave Lobby"] = new[]
        {
            "Disconnect / Leave Lobby", "Отключиться / Выйти из лобби", "연결 끊기 / 로비 나가기", "切断 / ロビー退出", "断开连接 / 离开大厅", "斷開連線 / 離開大廳",
            "Déconnexion / Quitter", "Disconnetti / Esci", "Trennen / Lobby verlassen", "Desconectar / Salir", "Desconectar / Sair", "Bağlantıyı Kes / Ayrıl", "Rozłącz / Opuść lobby", "ตัดการเชื่อมต่อ / ออก"
        },
        ["Message party..."] = new[]
        {
            "Message party...", "Сообщение отряду...", "파티에게 메시지...", "パーティにメッセージ...", "发送小队消息...", "傳送小隊訊息...",
            "Message au groupe...", "Messaggio al gruppo...", "Nachricht an Gruppe...", "Mensaje al grupo...", "Mensagem ao grupo...", "Takıma mesaj...", "Wiadomość do drużyny...", "ข้อความถึงปาร์ตี้..."
        },
        ["Send"] = new[]
        {
            "Send", "Отправить", "전송", "送信", "发送", "傳送",
            "Envoyer", "Invia", "Senden", "Enviar", "Enviar", "Gönder", "Wyślij", "ส่ง"
        },
        ["No messages yet..."] = new[]
        {
            "No messages yet...", "Сообщений пока нет...", "아직 메시지가 없습니다...", "メッセージはまだありません...", "暂无消息...", "尚無訊息...",
            "Aucun message...", "Nessun messaggio...", "Noch keine Nachrichten...", "Sin mensajes aún...", "Nenhuma mensagem ainda...", "Henüz mesaj yok...", "Brak wiadomości...", "ยังไม่มีข้อความ..."
        },
        ["Scene:"] = new[]
        {
            "Scene:", "Сцена:", "씬:", "シーン:", "场景:", "場景:",
            "Scène :", "Scena:", "Szene:", "Escena:", "Cena:", "Sahne:", "Scena:", "ฉาก:"
        },
        ["HarmonyX Patches:"] = new[]
        {
            "HarmonyX Patches:", "Патчи HarmonyX:", "HarmonyX 패치:", "HarmonyX パッチ:", "HarmonyX 补丁:", "HarmonyX 補丁:",
            "Patchs HarmonyX :", "Patch HarmonyX:", "HarmonyX-Patches:", "Parches HarmonyX:", "Patches HarmonyX:", "HarmonyX Yamaları:", "Łatki HarmonyX:", "แพตช์ HarmonyX:"
        },
        ["DOWN!"] = new[]
        {
            "DOWN!", "НОКД.", "기절!", "ダウン!", "濒死!", "瀕死!",
            "À TERRE!", "A TERRA!", "AM BODEN!", "¡CAÍDO!", "CAÍDO!", "DÜŞTÜ!", "POWAL.!", "ล้ม!"
        },
        ["REVIVE"] = new[]
        {
            "REVIVE", "РЕАНИМ.", "소생 중", "蘇生中", "救援中", "救援中",
            "RÉANIM.", "RIANIM.", "WIEDERB.", "REVIVIR", "REVIVER", "CANLAND.", "REANIM.", "ชุบชีวิต"
        },
        ["DOWNED!"] = new[]
        {
            "DOWNED!", "БЕЗ O2!", "산소 부족!", "酸素切れ!", "氧气耗尽!", "氧氣耗盡!",
            "SANS O2!", "SENZA O2!", "KEIN O2!", "¡SIN O2!", "SEM O2!", "O2 BİTTİ!", "BRAK O2!", "ออกซิเจนหมด!"
        },
        ["Blue Hole"] = new[]
        {
            "Blue Hole", "Бездна", "블루홀", "ブルーホール", "蓝洞", "藍洞",
            "Trou bleu", "Buco Blu", "Blue Hole", "Fosa Azul", "Buraco Azul", "Mavi Çukur", "Błękitna Dziura", "บลูโฮล"
        },
        ["Title"] = new[]
        {
            "Title", "Меню", "타이틀", "タイトル", "主菜单", "主選單",
            "Menu", "Menu", "Titel", "Menú", "Menu", "Menü", "Menu", "เมนูหลัก"
        },
        ["Boat"] = new[]
        {
            "Boat", "Лодка", "보트", "ボート", "船上", "船上",
            "Bateau", "Barca", "Boot", "Barco", "Barco", "Tekne", "Łódź", "เรือ"
        },
        ["Sushi Bar"] = new[]
        {
            "Sushi Bar", "Суши-бар", "초밥집", "寿司屋", "寿司店", "壽司店",
            "Bar à sushis", "Sushi Bar", "Sushi-Bar", "Bar de Sushi", "Sushi Bar", "Suşi Barı", "Bar Sushi", "ร้านซูชิ"
        },
        ["Branch"] = new[]
        {
            "Branch", "Филиал", "분점", "支店", "分店", "分店",
            "Succursale", "Filiale", "Filiale", "Sucursal", "Filial", "Şube", "Filia", "สาขา"
        },
        ["Farm"] = new[]
        {
            "Farm", "Ферма", "농장", "農場", "农场", "農場",
            "Ferme", "Fattoria", "Farm", "Granja", "Fazenda", "Çiftlik", "Farma", "ฟาร์ม"
        },
        ["Fish Farm"] = new[]
        {
            "Fish Farm", "Рыб. ферма", "양식장", "養殖場", "养鱼场", "養魚場",
            "Pisciculture", "Allevamento", "Fischfarm", "Piscifactoría", "Piscicultura", "Balık Çiftliği", "Hodowla ryb", "ฟาร์มปลา"
        },
        ["Village"] = new[]
        {
            "Village", "Деревня", "어인족 마을", "魚人族の村", "鲛人村", "鮫人村",
            "Village", "Villaggio", "Dorf", "Aldea", "Vila", "Köy", "Wioska", "หมู่บ้าน"
        },
        ["Jungle"] = new[]
        {
            "Jungle", "Джунгли", "정글", "ジャングル", "丛林", "叢林",
            "Jungle", "Giungla", "Dschungel", "Jungla", "Selva", "Orman", "Dżungla", "ป่า"
        },
        ["Dive"] = new[]
        {
            "Dive", "Нырнуть", "입수", "潜る", "下潜", "下潛",
            "Plonger", "Immergiti", "Tauchen", "Bucear", "Mergulhar", "Dal", "Nurkuj", "ดำน้ำ"
        },
        ["DIVE"] = new[]
        {
            "DIVE", "НЫРНУТЬ", "입수", "潜る", "下潜", "下潛",
            "PLONGER", "IMMERGITI", "TAUCHEN", "BUCEAR", "MERGULHAR", "DAL", "NURKUJ", "ดำน้ำ"
        },
        ["Boss Arena"] = new[]
        {
            "Boss Arena", "Арена босса", "보스전", "ボス戦", "Boss 战", "Boss 戰",
            "Arène de boss", "Arena Boss", "Boss-Arena", "Arena del jefe", "Arena do Chefe", "Boss Arenası", "Arena bossa", "ลานบอส"
        },
        ["Mirror"] = new[]
        {
            "Mirror", "зеркало", "거울", "鏡", "镜子", "鏡子",
            "Miroir", "Specchio", "Spiegel", "Espejo", "Espelho", "Ayna", "Lustro", "กระจก"
        },
        ["Escape Pod"] = new[]
        {
            "Escape Pod", "спасательную капсулу", "탈출 포드", "脱出ポッド", "逃生舱", "逃生艙",
            "Capsule de secours", "Capsula di fuga", "Rettungskapsel", "Cápsula de escape", "Cápsula de fuga", "Kaçış Kapsülü", "Kapsuła ratunkowa", "แคปซูลหนีภัย"
        },
        ["Finish dialogue before travelling!"] = new[]
        {
            "Finish dialogue before travelling!", "Дождитесь окончания диалога!", "대화를 끝낸 후 이동하세요!", "会話を終えてから移動してください！", "请先结束对话再移动！", "請先結束對話再移動！",
            "Terminez le dialogue avant de partir !", "Finisci il dialogo prima di spostarti!", "Beende erst den Dialog!", "¡Termina el diálogo antes de viajar!", "Termine o diálogo antes de viajar!", "Gitmeden önce diyaloğu bitirin!", "Zakończ dialog przed podróżą!", "จบการสนทนาก่อนเดินทาง!"
        },
        ["Teammate is still in dialogue!"] = new[]
        {
            "Teammate is still in dialogue!", "Напарник ещё в диалоге!", "팀원이 아직 대화 중입니다!", "仲間がまだ会話中です！", "队友仍在对话中！", "隊友仍在對話中！",
            "Un coéquipier est encore en dialogue !", "Un compagno è ancora in dialogo!", "Mitspieler ist noch im Dialog!", "¡Tu compañero sigue en un diálogo!", "Seu colega ainda está em diálogo!", "Takım arkadaşın hâlâ diyalogda!", "Towarzysz wciąż prowadzi dialog!", "เพื่อนร่วมทีมยังคุยอยู่!"
        },

        // Parameterized format templates
        ["fmt_wait_teammate"] = new[]
        {
            "Waiting for teammate... ({0}/{1})", "Ожидание напарника... ({0}/{1})", "팀원 대기 중... ({0}/{1})", "仲間を待機中... ({0}/{1})", "等待队友... ({0}/{1})", "等待隊友... ({0}/{1})",
            "En attente du coéquipier... ({0}/{1})", "In attesa del compagno... ({0}/{1})", "Warte auf Mitspieler... ({0}/{1})", "Esperando compañero... ({0}/{1})", "Aguardando colega... ({0}/{1})", "Takım arkadaşı bekleniyor... ({0}/{1})", "Oczekiwanie na towarzysza... ({0}/{1})", "รอเพื่อนร่วมทีม... ({0}/{1})"
        },
        ["fmt_teammate_ready_space"] = new[]
        {
            "Teammate ready — press [Space] ({0}/{1})", "Напарник готов — нажмите [Space] ({0}/{1})", "팀원 준비 완료 — [Space] 누르기 ({0}/{1})", "仲間が準備完了 — [Space]を押す ({0}/{1})", "队友已就绪 — 按 [Space] 继续 ({0}/{1})", "隊友已就緒 — 按 [Space] 繼續 ({0}/{1})",
            "Coéquipier prêt — appuyez sur [Space] ({0}/{1})", "Compagno pronto — premi [Space] ({0}/{1})", "Mitspieler bereit — [Space] drücken ({0}/{1})", "Compañero listo — pulsa [Space] ({0}/{1})", "Colega pronto — pressione [Space] ({0}/{1})", "Arkadaş hazır — [Space] tuşuna bas ({0}/{1})", "Towarzysz gotowy — naciśnij [Space] ({0}/{1})", "เพื่อนพร้อมแล้ว — กด [Space] ({0}/{1})"
        },
        ["fmt_wait_skip"] = new[]
        {
            "Waiting for dialogue skip... ({0}/{1})", "Ожидание пропуска диалога... ({0}/{1})", "대화 건너뛰기 대기 중... ({0}/{1})", "スキップ待機中... ({0}/{1})", "等待跳过对话... ({0}/{1})", "等待跳過對話... ({0}/{1})",
            "Attente pour passer... ({0}/{1})", "Attesa per saltare... ({0}/{1})", "Warte auf Überspringen... ({0}/{1})", "Esperando omitir... ({0}/{1})", "Aguardando pular... ({0}/{1})", "Atlama bekleniyor... ({0}/{1})", "Oczekiwanie na pominięcie... ({0}/{1})", "รอข้ามบทสนทนา... ({0}/{1})"
        },
        ["fmt_teammate_skip"] = new[]
        {
            "Teammate wants to skip ({0}/{1})", "Напарник хочет пропустить диалог ({0}/{1})", "팀원이 대화를 건너뛰려 합니다 ({0}/{1})", "仲間がスキップを希望 ({0}/{1})", "队友想要跳过对话 ({0}/{1})", "隊友想要跳過對話 ({0}/{1})",
            "Un coéquipier veut passer ({0}/{1})", "Un compagno vuole saltare ({0}/{1})", "Mitspieler möchte überspringen ({0}/{1})", "Compañero quiere omitir ({0}/{1})", "Colega quer pular ({0}/{1})", "Arkadaş atlamak istiyor ({0}/{1})", "Towarzysz chce pominąć ({0}/{1})", "เพื่อนต้องการข้าม ({0}/{1})"
        },
        ["fmt_wait_choice"] = new[]
        {
            "Waiting for teammate's choice (#{0})... ({1}/{2})", "Ожидание выбора напарника (ваш выбор: #{0})... ({1}/{2})", "팀원 선택 대기 중 (내 선택: #{0})... ({1}/{2})", "仲間の選択を待機中 (#{0})... ({1}/{2})", "等待队友选择 (你选了 #{0})... ({1}/{2})", "等待隊友選擇 (你選了 #{0})... ({1}/{2})",
            "Attente du choix (#{0})... ({1}/{2})", "Attesa scelta (#{0})... ({1}/{2})", "Warte auf Auswahl (#{0})... ({1}/{2})", "Esperando elección (#{0})... ({1}/{2})", "Aguardando escolha (#{0})... ({1}/{2})", "Seçim bekleniyor (#{0})... ({1}/{2})", "Oczekiwanie na wybór (#{0})... ({1}/{2})", "รอเพื่อนเลือก (#{0})... ({1}/{2})"
        },
        ["fmt_teammate_choice"] = new[]
        {
            "Teammate picked #{0} — pick your choice ({1}/{2})", "Напарник выбрал вариант #{0} — выберите свой ({1}/{2})", "팀원이 #{0} 선택 — 선택해 주세요 ({1}/{2})", "仲間が #{0} を選択 — 選んでください ({1}/{2})", "队友选择了 #{0} — 请做出选择 ({1}/{2})", "隊友選擇了 #{0} — 請做出選擇 ({1}/{2})",
            "Coéquipier a choisi #{0} — choisissez ({1}/{2})", "Compagno ha scelto #{0} — scegli ({1}/{2})", "Mitspieler wählte #{0} — wähle aus ({1}/{2})", "Compañero eligió #{0} — elige ({1}/{2})", "Colega escolheu #{0} — escolha ({1}/{2})", "Arkadaş #{0} seçti — seçimini yap ({1}/{2})", "Towarzysz wybrał #{0} — wybierz ({1}/{2})", "เพื่อนเลือก #{0} — เลือกคำตอบ ({1}/{2})"
        },
        ["fmt_split_choice"] = new[]
        {
            "Split vote resolved — unified choice: #{0}.", "Голоса разделились — принято единое решение: вариант #{0}.", "의견이 갈려 하나로 결정됨: #{0}번.", "意見が分かれたため決定: #{0}番。", "意见分歧 — 已统一选择第 #{0} 项。", "意見分歧 — 已統一選擇第 #{0} 項。",
            "Vote partagé — choix unifié : #{0}.", "Voto diviso — scelta unica: #{0}.", "Geteilte Wahl — einheitlich: #{0}.", "Voto dividido — decisión única: #{0}.", "Voto dividido — escolha única: #{0}.", "Oylar bölündü — ortak karar: #{0}.", "Podział głosów — wybrano: #{0}.", "เสียงแตก — ตกลงเลือกข้อ #{0}"
        },
        ["fmt_travel_wait"] = new[]
        {
            "Waiting for teammate: {0} ({1}/{2})", "Ожидание напарника: {0} ({1}/{2})", "팀원 대기 중: {0} ({1}/{2})", "仲間を待機中: {0} ({1}/{2})", "等待队友: {0} ({1}/{2})", "等待隊友: {0} ({1}/{2})",
            "En attente : {0} ({1}/{2})", "In attesa: {0} ({1}/{2})", "Warte auf Mitspieler: {0} ({1}/{2})", "Esperando: {0} ({1}/{2})", "Aguardando: {0} ({1}/{2})", "Bekleniyor: {0} ({1}/{2})", "Oczekiwanie: {0} ({1}/{2})", "รอเพื่อน: {0} ({1}/{2})"
        },
        ["fmt_travel_ready"] = new[]
        {
            "Teammate ready: {0} ({1}/{2})", "Напарник ждёт: {0} ({1}/{2})", "팀원 준비됨: {0} ({1}/{2})", "仲間が待機中: {0} ({1}/{2})", "队友已就位: {0} ({1}/{2})", "隊友已就位: {0} ({1}/{2})",
            "Coéquipier prêt : {0} ({1}/{2})", "Compagno pronto: {0} ({1}/{2})", "Mitspieler bereit: {0} ({1}/{2})", "Compañero listo: {0} ({1}/{2})", "Colega pronto: {0} ({1}/{2})", "Arkadaş hazır: {0} ({1}/{2})", "Towarzysz gotowy: {0} ({1}/{2})", "เพื่อนพร้อมแล้ว: {0} ({1}/{2})"
        },
        ["fmt_downed_banner"] = new[]
        {
            "OUT OF OXYGEN — DOWNED!\n<color=#F1F8FE>Teammate can swim close to revive you ({0}s)</color>",
            "КИСЛОРОД НА ИСХОДЕ!\n<color=#F1F8FE>Напарник может подплыть и оживить вас ({0}с)</color>",
            "산소 고갈 — 기절!\n<color=#F1F8FE>팀원이 가까이 와서 소생시킬 수 있습니다 ({0}초)</color>",
            "酸素切れ — ダウン！\n<color=#F1F8FE>仲間が近づくと蘇生できます ({0}秒)</color>",
            "氧气耗尽 — 濒死！\n<color=#F1F8FE>队友靠近即可救援你 ({0}秒)</color>",
            "氧氣耗盡 — 瀕死！\n<color=#F1F8FE>隊友靠近即可救援你 ({0}秒)</color>",
            "PLUS D'OXYGÈNE — À TERRE !\n<color=#F1F8FE>Un coéquipier peut vous réanimer ({0}s)</color>",
            "OSSIGENO ESAURITO — A TERRA!\n<color=#F1F8FE>Un compagno può rianimarti ({0}s)</color>",
            "KEIN SAUERSTOFF — AM BODEN!\n<color=#F1F8FE>Mitspieler kann dich wiederbeleben ({0}s)</color>",
            "¡SIN OXÍGENO — CAÍDO!\n<color=#F1F8FE>Un compañero puede revivirte ({0}s)</color>",
            "SEM OXIGÊNIO — CAÍDO!\n<color=#F1F8FE>Um colega pode reviver você ({0}s)</color>",
            "OKSİJEN BİTTİ — DÜŞTÜN!\n<color=#F1F8FE>Takım arkadaşın yaklaşıp canlandırabilir ({0}sn)</color>",
            "BRAK TLENU — POWALONY!\n<color=#F1F8FE>Towarzysz może cię reanimować ({0}s)</color>",
            "ออกซิเจนหมด — ล้มลง!\n<color=#F1F8FE>เพื่อนร่วมทีมว่ายมาช่วยชุบชีวิตได้ ({0}วิ)</color>"
        },
        ["fmt_escape_activated"] = new[]
        {
            "{0} activated {1} — extracting party to Boat!",
            "{0} активировал {1} — возвращаемся на лодку!",
            "{0}님이 {1} 작동 — 보트로 복귀합니다!",
            "{0}が{1}を起動 — ボートへ帰還します！",
            "{0}启动了{1} — 全队返回船上！",
            "{0}啟動了{1} — 全隊返回船上！",
            "{0} a activé {1} — retour au bateau !",
            "{0} ha attivato {1} — ritorno alla barca!",
            "{0} aktivierte {1} — Rückkehr zum Boot!",
            "{0} activó {1} — ¡regresando al barco!",
            "{0} ativou {1} — voltando ao barco!",
            "{0}, {1} etkinleştirdi — tekneye dönülüyor!",
            "{0} aktywował {1} — powrót na łódź!",
            "{0} เปิดใช้งาน {1} — กลับขึ้นเรือกัน!"
        }
    };

    public static string T(string key)
    {
        if (Table.TryGetValue(key, out var arr))
        {
            int idx = GetLangIndex(CurrentLanguage);
            if (idx >= 0 && idx < arr.Length && !string.IsNullOrEmpty(arr[idx]))
                return arr[idx];
            return arr[0];
        }
        return key;
    }

    public static string F(string key, params object[] args) => string.Format(T(key), args);

    public static string LookupByEnglish(string en, string ruFallback)
    {
        if (Table.TryGetValue(en, out var arr))
        {
            int idx = GetLangIndex(CurrentLanguage);
            if (idx >= 0 && idx < arr.Length && !string.IsNullOrEmpty(arr[idx]))
                return arr[idx];
            return arr[0];
        }
        return CurrentLanguage == Languages.Russian ? ruFallback : en;
    }
}
