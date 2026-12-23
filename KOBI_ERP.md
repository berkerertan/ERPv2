## KOBİ ürün hedefi · 14 Aralık 2026

Bir toptancı veya perakendeci eski cari kartlarını taşıyabilmeli, teklifi siparişe çevirebilmeli, mal kabulünden satış ve iadeye kadar stok hareketlerini izleyebilmeli ve satışın tahsilatını banka ekstresiyle kapatabilmeli. Üretim yapan işletmeler için ikinci kapsam, aynı stok ve maliyet kayıtlarını reçete ve iş emrinde kullanmaktır.

| İş akışı | Depoda görülen kapsam | Tamamlama ölçütü |
| --- | --- | --- |
| Veri taşıma | Borç kalemi, cari kart ve ürün kartı aktarımı. Ürün ve cari kartlar için Excel şablonu ve indirilebilir hata dosyası. Ürünlerde satır bazında, cari kartlarda işlem özetiyle önizleme | Cari ve ürün kartlarında aynı kodla tekrar yükleme entegrasyon testinden geçti. Aktarım geçmişim ekranı kullanıcı ve firma kapsamındaki işlem özetlerini gösterir. Ürün ve cari önizleme, kayıt ve tekrar yükleme özetleri API testinden geçti. Cari aktarımında iletişim, vergi, vade, risk, teslim süresi ve aktiflik alanları taşınır. Güncellemede dosyada yer almayan alanlar korunur. |
| Satış ve satın alma | Teklif, tedarikçi teklif toplama, sipariş onayı, irsaliye, fatura, iade ve POS | Onaylı satış siparişinden iki kısmi sevkiyat, tekrar gönderme ve kalan stok API testinden geçti. Her sevk irsaliyesinin ayrı faturalanması, mükerrer faturanın reddi ve taslak iptali sonrasında yeniden faturalama test edildi. Teslim edilmiş irsaliye satırından kısmi iade stok ve cari bakiyeye işlenir. İade kaydından fatura taslağı oluşturulur. GİB gönderimi ve resmî belge doğrulaması açık. |
| Depo | Barkod, çoklu depo, sayım oturumu, fire ve satın alma önerileri | Çevrimdışı kuyruk firma ve kullanıcıya bağlıdır. Sayım oturumu ve stok hareketleri tek işlemde kaydedilir. Sayım geçmişi, tamamlandıktan sonra girilen geçmiş tarihli hareketlerin ürün bazında net miktarını gösterir. Tarayıcıda bağlantı kesintisi testi açık. |
| Finans | Cari risk, tahsilat planı, çek/senet, kasa, banka, hesap planı ve yevmiye | Kayıtlı TL banka satırı uygun cari tahsilat veya ödemeyle eşleştirilebilir. Kullanıcı eşleştirmeyi kaldırabilir ve hesap bazında açık tahsilat ve ödemeleri görebilir. Banka ekstresi, standart CSV biçiminde referansla tekrar kontrolü yapılarak toplu aktarılabilir. Bankaya özgü biçimler açık. Cari detayında kayıtlı bakiye, devir, satış, alış, tahsilat, ödeme ve işlenmiş iade kaynaklarıyla karşılaştırılabilir. Önceki sürümde cari bakiyeye işlenmemiş onaylı iadeler ayrıca işaretlenir. Bakiye değişiklikleri SQL Server ve SQLite üzerinde veritabanı işlemiyle birlikte kayda alınır. Cari detayında UTC kayıt tarihine göre dönem başı ve sonu bakiyeleri ile değişiklikler görüntülenebilir. Geçmiş kayıt kapsamı özelliğin kurulduğu zamandan başlar. Kasa ve banka için bağımsız cari hareket eşleştirme ve iptal, aynı döviz cinsinde çift taraflı virman, tekrar gönderme kontrolü ve virman iptali API ile doğrulandı. Finans ekranında TL toplamları ve diğer para birimleri ayrı gösterilir. Farklı para birimleri arasında işlem anında girilen kurla dönüşüm, hedef tutarın kuruşa yuvarlanması ve iki bakiyenin iptal ile geri alınması API testinden geçti. Kur ve para birimleri her iki harekette saklanır. Firma, tarih ve para birimi çifti bazında manuel günlük kur kaydı virman ekranından güncellenebilir ve seçilen tarihe ait kur kullanılabilir. Firma izolasyonu, güncelleme ve tarih filtresi API testiyle doğrulandı. Virman ekranında TCMB tarihli bülteninden alış ve satış yönlü kur önerisi alınabilir. Çoklu döviz birimi ve çapraz kur dönüşümü, tarih doğrulaması ve bulunamayan bülten durumları test edildi. Bağımsız finans hareketlerinde yabancı para tutarı ve işlem kuru saklanarak cari TL karşılığı oluşturulur; düzenleme ve iptal SQL Server ve SQLite ile test edildi. Döviz cinsinden cari açık kalemleri, kasa/banka döviz mutabakatı, düzenli otomatik kur kaydı ve kur farkı muhasebesi açık. [TCMB gösterge kurları](https://www.tcmb.gov.tr/wps/wcm/connect/TR/TCMB%2BTR/Main%2BMenu/Temel%2BFaaliyetler/Doviz%2BEfektif/Doviz%2Bve%2BEfektif%2BPiyasalari/Gosterge%2BNiteligindeki%2BKurlar) |
| e-Belge | Ticari fatura ve irsaliye modelleri mevcut. Gönderim uç noktası entegratör yokken 503 döndürür ve taslağı korur. | Entegratör test ortamında gönderim, durum sorgusu, ret ve tekrar denemeyi belge bazında doğrulamak |
| Üretim ve maliyet | Mamul ve hammadde stok kartlarına bağlı reçeteler, depo bazında iş emri ve kısmi üretim | Her parti hammadde sarfı, fire ve mamul girişini birlikte kaydeder. Hammaddeye fiilî fire girilebilir. |
| Personel ve sabit kıymet | Şube sicili, izin hak edişi ve onayı, demirbaş zimmeti, amortisman fişi ve yetkili kullanıcı için aylık bordro kaydı | Onaylanan izinler tanımlı bakiyeden düşer. Bordroda girilen brüt ve kesintiden net tutar gösterilir. Mevzuata dayalı bordro hesaplaması ve otomatik izin hak edişi açık. |

İlk öncelik veri taşıma ve günlük ticaret akışlarının doğrulanmasıdır. İkinci öncelik depo sürekliliği, banka mutabakatı ve e-belgedir. Üretim, personel ve sabit kıymetler sektör bazında ele alınmalıdır. Yukarıdaki kabul ölçütleri açık işleri de içerir.

### Araştırmanın dayanakları

- DİA, cari yaşlandırma, risk ve döviz takibini birlikte sunuyor. Resmî muhasebe, personel ve demirbaş ayrı ürün kapsamları. [Çözümler](https://www.dia.com.tr/cozumler/) · [DİA Akademi](https://www.diaakademi.com/faq/moduller/)
- Logo GO Wings sipariş açığını satın alma ile ilişkilendiriyor. Logo İşbaşı Excel ile stok taşımayı destekliyor. [GO Wings broşürü](https://cdn.logo.com.tr/files/logocomtr/Uploads/Documents/logo-go-wings-tanitim-brosuru-tr.pdf) · [İşbaşı stok takibi](https://isbasi.com/stok-takibi)
- Bir toptan/perakende kullanıcısı çoklu depoya, geçmiş tarihli hareketlerin sayımla ilişkisine ve benzer isimle açılan stok kartlarına dikkat çekiyor. Bu tekil deneyim sayım regresyon senaryosu için dayanak sağlıyor. [DonanımHaber karşılaştırması](https://forum.donanimhaber.com/parasut-bizimhesap-karsilastirmasi--141932454)
- Şikayetvar'daki bildirimlerde müşteri ve tedarikçi listesi aktarımı, cari ekstre ve yoğun dönemde belge işlemlerinin aksaması anlatılıyor. Bunlar sıklığı ölçülmemiş kullanıcı beyanları. [Aktarım bildirimleri](https://www.sikayetvar.com/logo-isbasi) · [Belge işlemleri bildirimi](https://www.sikayetvar.com/logo-isbasi/logo-isbasi-modullerindeki-kesintisiz-sorunlar-ve-destek-eksikligi-is-akisini-aksatiyor)
## DİA ve Logo ile iş akışı karşılaştırması

DİA'nın çözüm kataloğu e-Dönüşüm, e-Banka, dış ticaret, saha satış, teknik servis, B2B/B2C, mağaza, restoran ve otel süreçlerini de kapsıyor. Logo Tiger Wings Enterprise üretim kapasitesi, rota planlama ve kalite kontrolü ERP ile bütünleştiriyor. Logo ürün ailesinde WMS, CRM, iş akışları ve iş analitiği ayrı çözümler olarak da sunuluyor. [DİA çözümleri](https://www.dia.com.tr/cozumler/) · [Logo Tiger Wings Enterprise](https://www.logo.com.tr/urun/logo-tiger-wings-enterprise) · [Logo üretim planlama rehberi](https://cdn.logo.com.tr/files/logocomtr/Uploads/Documents/ERP_uretim_planlama_surecleri_21.08.2023.pdf)

| Alan | Kapsamı doğrulayacak senaryo |
| --- | --- |
| Sipariş ve WMS | Aynı stok için eşzamanlı rezervasyon, lot ve raf bazında toplama, kısmi sevk, iade ve izlenebilirlik |
| Üretim ve kalite | Çok seviyeli reçeteyi patlatmak, malzeme ve kapasite açığını zamanlamak, uygunsuz partiyi karantinaya almak ve gerçek maliyeti karşılaştırmak |
| Finans ve dış ticaret | Banka hareketi, ön ödeme ve faturayı aynı işlemle ilişkilendirmek, kur farkı ve ithalat maliyetini belge satırlarına dağıtmak |
| e-Dönüşüm | e-Fatura, e-Arşiv ve e-İrsaliyeyi test entegratöründe yaşam döngüsüyle doğrulamak, e-Defter, e-Mutabakat ve diğer belge türlerini ayrı senaryolarla izlemek |
| İK ve sabit kıymet | Puantajdan bordro dönemine ilerlemek, tutarları bağımsız örnekle karşılaştırmak ve yetkili kullanıcıyla muhasebeye aktarmak |
| CRM, saha ve servis | Fırsattan satışa ilerlemek, mobil siparişi eşitlemek, seri numarasıyla garanti ve servis geçmişini izlemek |
| B2B, B2C ve pazaryeri | Sipariş ve iade tekrarlarında tek işlem üretmek, kanal stoklarını uzlaştırmak ve işlem hatasını kullanıcıya göstermek |
| Proje, iş zekâsı ve otomasyon | Proje maliyetini kaynak fişlerine kadar açmak, bir onay kuralını yetkiyle çalıştırmak ve sonucu raporlamak |
| Sektörel operasyon | Mağaza vardiya kapanışı, restoran masa ve adisyon akışı, otel rezervasyonundan hesap kapanışına kadar ayrı doğrulamalar |

Her akış için gerçek API ve kalıcı veri, firma izolasyonu, rol sınırı, denetim kaydı, hata ve tekrar deneme senaryoları ile normal kullanıcı ekranı doğrulanır. Performans karşılaştırmasında veri hacmi, eşzamanlı kullanıcı sayısı ve p95 süreleri birlikte kaydedilir. Kullanım kolaylığı için başlangıç ve bitiş adımları aynı uçtan uca senaryoda ölçülür. Tablo geliştirme kapsamını gösterir ve senaryoların tamamlanma kanıtı test sonuçlarında tutulur.

### Stok hareketi listesi performans ölçümü

16 Aralık 2026 yerel ölçümünde SQL Server LocalDB üzerinde tek depo ve ürüne ait 100.000 sentetik hareket kullanıldı. Depo, ürün ve referans filtresiyle 50 satırlık ilk sayfa, 8 eşzamanlı istek akışında toplam 160 kez okundu. Isınma isteklerinden sonra p50 187,8 ms, p95 199,4 ms ve en uzun yanıt 271,1 ms ölçüldü. Süreler test sunucusunda HTTP isteği ve yanıtın okunmasını kapsıyor. Eski sürümle karşılaştırma ve üretim ortamı ölçümü açık.

Stok bakiyesinde hareketler SQL tarafında depo ve ürün bazında toplanır. Aynı sentetik veri hacmiyle ikinci çalıştırmada, 8 eşzamanlı akış ve 160 istek için bakiye uç noktasında p50 74,2 ms, p95 81,8 ms ve en uzun yanıt 85,3 ms ölçüldü. Test bütün yanıtların 100.000 adet bakiye döndürdüğünü kontrol etti. Bu örnek tek depo ve ürünü kapsıyor. Çok sayıda farklı ürün ve depo içeren veri ile üretim ortamı ayrı ölçülmeli.

```powershell
$env:ERP_RUN_STOCK_BENCHMARK = '1'
dotnet test --filter FullyQualifiedName~FilteredStockMovementLatency --logger 'console;verbosity=detailed'
```
