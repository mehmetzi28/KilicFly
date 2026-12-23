using System.Globalization;

namespace KilicFly.Core;

public sealed record Landmark(string Name, double Lat, double Lon);

/// <summary>Well-known sights for sightseeing tours. Positions are from Wikidata (CC0).</summary>
public static class Landmarks
{
    public static IReadOnlyList<Landmark> All { get; } = Data.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(l => l.Split(';'))
        .Select(p => new Landmark(p[0], double.Parse(p[1], CultureInfo.InvariantCulture), double.Parse(p[2], CultureInfo.InvariantCulture)))
        .ToList();

    // A constant, so it is there before All is filled.
    private const string Data =
        """
        1915 Çanakkale Bridge;40.3399;26.6367
        Abu Simbel;22.3369;31.6256
        Acropolis of Athens;37.9717;23.7261
        Afsluitdijk;53.0;5.1667
        Akashi Kaikyo Bridge;34.6164;135.0203
        Akdamar Island;38.3417;43.0356
        Alanya Castle;36.5333;31.9933
        Alaçatı;38.2814;26.3742
        Alhambra;37.1763;-3.5882
        Amalfi;40.6333;14.6028
        Amasra;41.747;32.3856
        Amber Fort;26.9859;75.8507
        Angel Falls;5.9701;-62.5362
        Angel of the North;54.9141;-1.5894
        Angkor Wat;13.4125;103.8667
        Ani;40.5075;43.5728
        Antelope Island;40.9581;-112.207
        Anıtkabir;39.925;32.8369
        Aphrodisias;37.709;28.7223
        Arenal Volcano;10.4625;-84.7033
        Aspendos;36.9389;31.1722
        Assos;39.4916;26.3397
        Aswan High Dam;23.9714;32.8802
        Atatürk Dam;37.4817;38.3175
        Atomium;50.895;4.3414
        Ayder;40.9525;41.1021
        Ayvalık;39.3167;26.7
        Aït Benhaddou;31.05;-7.1333
        Ağva;41.1333;29.85
        Bay of Kotor;42.45;18.67
        Beachy Head;50.7375;0.2475
        Belém Tower;38.6914;-9.2158
        Big Ben;51.5007;-0.1245
        Biltmore Estate;35.54;-82.5519
        Bixby Bridge;36.3714;-121.902
        Blackpool Tower;53.8158;-3.0553
        Bodrum Castle;37.0317;27.4294
        Borobudur;-7.6079;110.2038
        Bosphorus Bridge;41.0456;29.034
        Bran Castle;45.515;25.3671
        Brandenburg Gate;52.5163;13.3777
        Burj Al Arab;25.1414;55.1853
        Burj Khalifa;25.1972;55.2742
        Büyükada;40.8578;29.12
        CN Tower;43.6428;-79.3871
        Cabo da Roca;38.7808;-9.5006
        Caernarfon Castle;53.1393;-4.2769
        Calanques;43.2094;5.4492
        Cape Byron Light;-28.6386;153.6363
        Cape Hatteras Lighthouse;35.2506;-75.5288
        Cape Horn;-55.98;-67.2892
        Cape Point;-34.3572;18.4975
        Carcassonne;43.2158;2.3514
        Castel del Monte;41.0848;16.2709
        Charles Bridge;50.0864;14.4119
        Chichen Itza;20.6831;-88.5686
        Chillon Castle;46.4142;6.9275
        Chocolate Hills;9.9167;124.1667
        Christ the Redeemer;-22.9519;-43.2105
        Château Frontenac;46.8118;-71.2054
        Château de Chambord;47.6161;1.5172
        Cliffs of Moher;52.9361;-9.4708
        Cologne Cathedral;50.9414;6.9583
        Colosseum;41.8903;12.4922
        Corinth Canal;37.927;22.9946
        Crater Lake;42.9436;-122.1067
        Cumalıkızık;40.1752;29.1727
        Delphi;38.4833;22.5
        Derinkuyu underground city;38.3734;34.735
        Devils Tower;44.5903;-104.7153
        Diamond Head;21.2597;-157.8117
        Didyma;37.385;27.2564
        Diocletian's Palace;43.5081;16.4383
        Dome of the Rock;31.7781;35.2353
        Dry Tortugas;24.6286;-82.8733
        Dune of Pilat;44.59;-1.2117
        Easter Island;-27.12;-109.35
        Edinburgh Castle;55.9487;-3.2007
        Eiffel Tower;48.8583;2.2945
        Eilean Donan;57.2742;-5.5161
        Empire State Building;40.7483;-73.9856
        Ephesus;37.9406;27.3394
        Eyjafjallajökull;63.6333;-19.6
        Fethiye;36.6206;29.1142
        Flame Towers;40.3597;49.8261
        Forbidden City;39.9158;116.3908
        Fort Boyard;45.9996;-1.2139
        Fort Sumter;32.7525;-79.8744
        Forth Bridge;55.9984;-3.3876
        Galata Tower;41.0256;28.9742
        Gateway Arch;38.6246;-90.185
        Gateway of India;18.9218;72.8347
        Geirangerfjord;62.0944;7.0806
        Giant's Causeway;55.2408;-6.5117
        Glenfinnan Viaduct;56.8763;-5.4317
        Golden Gate Bridge;37.8197;-122.4786
        Grand Canyon;36.0533;-112.1394
        Great Blue Hole;17.3156;-87.5344
        Great Wall of China;40.4314;116.5644
        Guggenheim Museum Bilbao;43.2688;-2.9341
        Gullfoss;64.3273;-20.1194
        Göbekli Tepe;37.2231;38.9225
        Göreme;38.6431;34.8289
        Hadrian's Wall;55.0242;-2.2925
        Hagia Sophia;41.0083;28.98
        Hallstatt;47.5558;13.6467
        Harran;36.8708;39.025
        Hassan II Mosque;33.6073;-7.6326
        Hattusa;40.0197;34.6153
        Hearst Castle;35.6853;-121.1678
        Heligoland;54.1825;7.8853
        Himeji Castle;34.8394;134.6936
        Hobbiton Movie Set;-37.8575;175.6797
        Hohenzollern Castle;48.3236;8.9674
        Hollywood Sign;34.1341;-118.3217
        Hong Kong–Zhuhai–Macau Bridge;22.2824;113.775
        Hoover Dam;36.0158;-114.7378
        Horseshoe Bend;36.8794;-111.5139
        Humber Bridge;53.7069;-0.45
        Hungarian Parliament Building;47.5069;19.0456
        Hạ Long Bay;20.9;107.2
        Iguazu Falls;-25.6953;-54.4367
        Ihlara;38.2408;34.3061
        Ishak Pasha Palace;39.5206;44.1289
        Isola Bella;45.8954;8.5271
        Itaipu Dam;-25.4078;-54.59
        Itsukushima Shrine;34.2958;132.3201
        Karlštejn Castle;49.9395;14.1879
        Kata Tjuta;-25.3;130.7593
        Kaş;36.1997;29.6403
        Keban Dam;38.8069;38.7569
        Kekova;36.1833;29.8833
        Kinderdijk;51.8833;4.6333
        Knidos;36.6902;27.3716
        Knossos;35.298;25.1632
        Krak des Chevaliers;34.7569;36.2947
        Kronborg;56.0386;12.6219
        Kuşadası;37.8632;27.2669
        Kīlauea;19.4211;-155.2868
        Kızkalesi;36.4606;34.145
        Lake Bafa;37.5013;27.437
        Lake Balaton;46.85;17.72
        Lake Bled;46.3644;14.0947
        Lake Eğirdir;37.9936;30.8884
        Lake Salda;37.5508;29.6833
        Lake Sapanca;40.7167;30.25
        Lake Tekapo;-43.9;170.525
        Lake Van;38.6333;42.8167
        Lake İznik;40.4436;29.5083
        Land's End;50.0677;-5.7152
        Le Morne Brabant;-20.4606;57.3136
        Leaning Tower of Pisa;43.723;10.3966
        Letoon;36.3319;29.2897
        Lindisfarne;55.68;-1.8025
        Lion's Mound;50.6781;4.4054
        Lions Gate Bridge;49.3153;-123.1383
        Loch Ness;57.3;-4.45
        Lorelei;50.1393;7.7287
        Luxor Temple;25.7;32.6392
        Mackinac Bridge;45.815;-84.7281
        Maiden's Tower;41.0211;29.0042
        Malbork Castle;54.0397;19.0278
        Marina Bay Sands;1.2825;103.86
        Marmaris;36.8564;28.2711
        Masada;31.3156;35.3539
        Melbourne Cricket Ground;-37.8199;144.9834
        Meteor Crater;35.0281;-111.0233
        Meteora;39.7125;21.6267
        Milford Sound;-44.6167;167.8667
        Millau Viaduct;44.0803;3.0225
        Mont-Saint-Michel;48.6358;-1.5103
        Monte Cassino;41.49;13.8139
        Montserrat;41.6054;1.8115
        Monument Valley;36.9833;-110.1
        Mount Bromo;-7.9431;112.9539
        Mount Nemrut;37.9807;38.7408
        Mount Rushmore;43.8789;-103.4592
        Mount St. Helens;46.2003;-122.1894
        Mount Vesuvius;40.8226;14.4292
        Mount Washington;44.2708;-71.3035
        Myra;36.2508;29.9936
        Møns Klint;54.9642;12.5522
        Nazca lines;-14.6975;-75.135
        Neuschwanstein Castle;47.5575;10.7494
        Ngorongoro Crater;-3.21;35.46
        Niagara Falls;43.08;-79.071
        North Cape;71.1725;25.7844
        Nysa on the Maeander;37.8878;28.1512
        Old Faithful;44.4605;-110.8281
        Olduvai Gorge;-2.9833;35.35
        Omaha Beach;49.3689;-0.8686
        Oriental Pearl Tower;31.2417;121.4947
        Osaka Castle;34.6872;135.5258
        Osman Gazi Bridge;40.755;29.5156
        Palace of Versailles;48.8047;2.1203
        Palm Jumeirah;25.1172;55.1344
        Pamukkale;37.9236;29.1223
        Panama Canal;9.12;-79.75
        Patara;36.2606;29.3134
        Peggys Cove;44.4936;-63.9167
        Pena Palace;38.7878;-9.3906
        Pergamon;39.1167;27.1833
        Perito Moreno Glacier;-50.4932;-73.128
        Persepolis;29.935;52.89
        Petra;30.3289;35.4403
        Petronas Towers;3.1578;101.7117
        Phaselis;36.5236;30.5522
        Phi Phi Islands;7.7333;98.7667
        Piazza San Marco;45.434;12.338
        Plaza de España;37.3771;-5.9869
        Pointe du Hoc;49.3979;-0.9894
        Pompeii;40.7506;14.4897
        Pont du Gard;43.9473;4.5355
        Port Arthur;-43.1564;147.8472
        Portofino;44.3042;9.2072
        Predjama Castle;45.8152;14.1276
        Preikestolen;58.9867;6.1875
        Princes' Islands;40.8753;29.0944
        Pyramids of Giza;29.9761;31.1328
        Rangitoto Island;-36.7867;174.8601
        Rhine Falls;47.6772;8.6158
        Rila Monastery;42.1344;23.3396
        Rio–Antirrio Bridge;38.3214;21.7728
        Robben Island;-33.805;18.37
        Rock of Cashel;52.52;-7.89
        Rock of Gibraltar;36.1258;-5.3431
        Royal Gorge Bridge;38.4617;-105.325
        Rumelihisarı;41.0847;29.0561
        Rumkale;37.2708;37.8379
        Safranbolu;41.2494;32.6832
        Sagrada Família;41.4037;2.1743
        Sakurajima;31.5806;130.6581
        San Marino;43.9333;12.4667
        Santorini;36.4036;25.3964
        Sardis;38.4883;28.0403
        Schönbrunn Palace;48.1848;16.3123
        Selimiye Mosque;41.6781;26.5594
        Seven Mile Bridge;24.6819;-81.2239
        Sheikh Zayed Grand Mosque;24.412;54.474
        Shiprock;36.6875;-108.836
        Side;36.7667;31.3886
        Sigiriya;7.9569;80.7597
        Sinop Fortress;42.0237;35.1506
        Sky Tower;-36.8485;174.7623
        Space Needle;47.6204;-122.3491
        Stari Most;43.3373;17.815
        Statue of Liberty;40.6892;-74.0444
        Statue of Unity;21.838;73.7191
        Stone Mountain;33.8059;-84.1454
        Stonehenge;51.1789;-1.8261
        Stromboli;38.804;15.2233
        Sugarloaf Mountain;-22.9494;-43.1567
        Sumela Monastery;40.69;39.6583
        Suomenlinna;60.1436;24.9844
        Sydney Opera House;-33.8571;151.2149
        Taal Volcano;14.01;120.9975
        Table Mountain;-33.9622;18.4135
        Taipei 101;25.0336;121.5647
        Taj Mahal;27.175;78.0419
        Tanah Lot;-8.6211;115.0867
        Temple of Artemis;37.9497;27.3639
        Temple of Poseidon;37.6502;24.0246
        Teotihuacan;19.6925;-98.8439
        The Needles;50.6627;-1.5893
        The Twelve Apostles;-38.6406;143.0494
        Three Gorges Dam;30.8239;111.0037
        Tikal;17.2221;-89.6236
        Tokyo Skytree;35.7101;139.8107
        Tokyo Tower;35.6586;139.7456
        Tower Bridge;51.5056;-0.0753
        Troy;39.9575;26.2389
        USS Arizona Memorial;21.3649;-157.95
        Uluru;-25.345;131.0361
        United States Capitol;38.8897;-77.0092
        Uzungöl;40.6193;40.2949
        Uçhisar;38.6289;34.8039
        Valle dei Templi;37.2897;13.59
        Vehicle Assembly Building;28.5863;-80.6513
        Verdon Gorge;43.7378;6.3639
        Victoria Falls;-17.9248;25.8581
        Victoria Peak;22.2755;114.1438
        Walls of Dubrovnik;42.64;18.108
        Wawel Castle;50.0544;19.9366
        White Cliffs of Dover;51.1347;1.3571
        White Island;-37.52;177.1825
        Whitehaven Beach;-20.2827;149.0349
        Willis Tower;41.8786;-87.6358
        Windsor Castle;51.4839;-0.6044
        Xanthos;36.3571;29.3193
        Yavuz Sultan Selim Bridge;41.2031;29.1117
        Zeppelin Museum;47.6506;9.483
        Zilkale;40.9592;40.963
        Çamlıca Tower;41.0164;29.0655
        Çanakkale Martyrs' Memorial;40.0502;26.2193
        Çatalca;41.1425;28.4583
        Çeşme;38.3016;26.3739
        Étretat;49.7064;0.2067
        Ölüdeniz;36.5667;29.1447
        Øresund Bridge;55.5764;12.8216
        Þingvellir;64.2581;-21.125
        Şile;41.1764;29.6128
        """;
}
