namespace Jogeoai.Domain;

/// <summary>
/// 常见品牌在中文回答里的几种叫法：中文名、英文名，以及说手机时用来代替品牌名的系列（带 * 的）。
/// 模型列品牌名单时常漏掉其中一种，条数就会偏低，说到它的话也算不到它名下。这里只给名单或访客填写内容里已有的品牌补叫法，不会多出品牌。
/// 不收容易和普通词语、型号混淆的名字：两个字母的缩写（HP）、普通英文词（Sharp、Dove）；也不收 iPad、ThinkPad 这类产品线，访客可能就是在查它。
/// </summary>
internal static class InsightAliases
{
    private static readonly string[] Lines =
    [
        // 手机、电脑、影像
        "苹果|Apple|iPhone*", "三星|Samsung|Galaxy*", "华为|Huawei", "荣耀|Honor", "小米|Xiaomi", "红米|Redmi", "一加|OnePlus", "真我|realme", "谷歌|Google|Pixel*|Google Pixel*", "摩托罗拉|Motorola|moto",
        "索尼|Sony", "魅族|Meizu", "努比亚|nubia", "红魔|RedMagic", "黑鲨|Black Shark", "中兴|ZTE", "联想|Lenovo", "戴尔|Dell", "华硕|ASUS", "宏碁|Acer", "微软|Microsoft", "佳能|Canon", "尼康|Nikon",
        "大疆|DJI", "影石|Insta360",
        // 家电
        "美的|Midea", "格力|Gree", "海尔|Haier", "海信|Hisense", "卡萨帝|Casarte", "松下|Panasonic", "西门子|Siemens", "博世|Bosch", "飞利浦|Philips", "戴森|Dyson", "惠而浦|Whirlpool", "伊莱克斯|Electrolux",
        "大金|Daikin", "三菱|Mitsubishi", "日立|Hitachi", "东芝|Toshiba", "科沃斯|Ecovacs", "石头|Roborock", "追觅|Dreame", "云鲸|Narwal", "添可|Tineco", "苏泊尔|Supor", "九阳|Joyoung", "摩飞|Morphy Richards",
        "膳魔师|Thermos", "象印|Zojirushi", "双立人|Zwilling",
        // 汽车
        "特斯拉|Tesla", "宝马|BMW", "奔驰|Mercedes-Benz|Benz", "奥迪|Audi", "大众|Volkswagen", "丰田|Toyota", "本田|Honda", "日产|Nissan", "沃尔沃|Volvo", "保时捷|Porsche", "雷克萨斯|Lexus", "凯迪拉克|Cadillac",
        "比亚迪|BYD", "蔚来|NIO", "小鹏|XPeng", "极氪|Zeekr", "路虎|Land Rover", "捷豹|Jaguar",
        // 服饰、运动、户外
        "耐克|Nike", "阿迪达斯|adidas", "彪马|Puma", "安踏|Anta", "李宁|Li-Ning", "特步|Xtep", "斯凯奇|Skechers", "新百伦|New Balance", "亚瑟士|Asics", "匡威|Converse", "优衣库|Uniqlo", "北面|The North Face",
        "始祖鸟|Arc'teryx", "巴塔哥尼亚|Patagonia", "哥伦比亚|Columbia", "凯乐石|Kailas", "探路者|Toread", "波司登|Bosideng", "加拿大鹅|Canada Goose", "盟可睐|Moncler", "迪卡侬|Decathlon", "露露乐蒙|lululemon", "蕉下|Beneunder", "蕉内|Bananain",
        // 美妆、个护
        "雅诗兰黛|Estée Lauder|Estee Lauder", "兰蔻|Lancôme|Lancome", "欧莱雅|L'Oréal|L'Oreal", "资生堂|Shiseido", "玉兰油|OLAY", "科颜氏|Kiehl's", "倩碧|Clinique", "迪奥|Dior", "香奈儿|Chanel", "圣罗兰|YSL",
        "海蓝之谜|La Mer", "理肤泉|La Roche-Posay", "薇姿|Vichy", "雅漾|Avène|Avene", "适乐肤|CeraVe", "丝塔芙|Cetaphil", "珀莱雅|Proya", "薇诺娜|Winona", "高露洁|Colgate", "欧乐|Oral-B", "飞科|Flyco",
        // 餐饮、食品、母婴
        "星巴克|Starbucks", "瑞幸|Luckin", "麦当劳|McDonald's", "肯德基|KFC", "汉堡王|Burger King", "必胜客|Pizza Hut", "雀巢|Nestlé|Nestle", "可口可乐|Coca-Cola", "百事|Pepsi", "蒙牛|Mengniu", "伊利|Yili",
        "飞鹤|Feihe", "惠氏|Wyeth", "美赞臣|Mead Johnson", "爱他美|Aptamil", "达能|Danone", "依云|Evian",
        // 家居、建材
        "宜家|IKEA", "无印良品|MUJI", "科勒|Kohler", "高仪|Grohe", "汉斯格雅|Hansgrohe", "多乐士|Dulux", "立邦|Nippon Paint", "丝涟|Sealy", "席梦思|Simmons", "舒达|Serta",
        // 企业软件、工业
        "金蝶|Kingdee", "用友|Yonyou", "浪潮|Inspur", "飞书|Feishu", "钉钉|DingTalk", "企业微信|WeCom", "赛富时|Salesforce", "甲骨文|Oracle", "思爱普|SAP", "阿里云|Aliyun|Alibaba Cloud", "腾讯云|Tencent Cloud",
        "华为云|Huawei Cloud", "格兰富|Grundfos", "威乐|Wilo", "荏原|Ebara", "苏尔寿|Sulzer", "施耐德|Schneider", "艾默生|Emerson", "霍尼韦尔|Honeywell", "欧姆龙|Omron", "发那科|Fanuc", "库卡|KUKA",
        // 酒店、旅行
        "希尔顿|Hilton", "万豪|Marriott", "洲际|InterContinental", "凯悦|Hyatt", "缤客|Booking", "爱彼迎|Airbnb", "安可达|Agoda", "携程|Ctrip"
    ];

    // How a category that means phones ends. "手机壳" and "手机支架" are things for a phone.
    private static readonly string[] PhoneCategories = ["手机", "手机品牌", "手机产品", "旗舰机", "折叠屏", "折叠机", "千元机", "安卓机", "智能机", "老人机"];
    private static readonly (string[] Names, HashSet<string> Spellings)[] Phones = Read(isPhone: true), Others = Read(isPhone: false);

    /// <summary>每一项是同一个品牌的几种叫法，以及它们经过 <see cref="InsightText.Fold(string)"/> 的形式。</summary>
    /// <param name="category">访客填写的品类。说的不是手机时，iPhone 是产品要连接的设备（「安卓和 iPhone 都能用」），不是品牌。</param>
    internal static (string[] Names, HashSet<string> Spellings)[] For(string category)
        => PhoneCategories.Any(end => category.TrimEnd().EndsWith(end, StringComparison.Ordinal)) ? Phones : Others;

    /// <summary>名称本身就是名单里的品牌，或者只有一种叫法的 OPPO、vivo。</summary>
    internal static bool Knows(string name) => InsightText.Fold(name) is var folded && (folded is "oppo" or "vivo" || Phones.Any(line => line.Spellings.Contains(folded)));

    private static (string[], HashSet<string>)[] Read(bool isPhone) => [.. Lines.Select(line => line.Split('|').Where(name => isPhone || !name.EndsWith('*')).Select(name => name.TrimEnd('*')).ToArray())
        .Select(names => (names, names.Select(InsightText.Fold).ToHashSet(StringComparer.Ordinal)))];
}
