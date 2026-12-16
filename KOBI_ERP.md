## KOBİ ürün hedefi · 14 Aralık 2026

Bir toptancı veya perakendeci eski cari kartlarını taşıyabilmeli, teklifi siparişe çevirebilmeli, mal kabulünden satış ve iadeye kadar stok hareketlerini izleyebilmeli ve satışın tahsilatını banka ekstresiyle kapatabilmeli. Üretim yapan işletmeler için ikinci kapsam, aynı stok ve maliyet kayıtlarını reçete ve iş emrinde kullanmaktır.

| İş akışı | Depoda görülen kapsam | Tamamlama ölçütü |
| --- | --- | --- |
| Veri taşıma | Borç kalemi, cari kart ve ürün kartı aktarımı. Ürünler için Excel şablonu, satır bazında önizleme ve indirilebilir hata dosyası | Cari ve ürün kartlarında aynı kodla tekrar yükleme entegrasyon testinden geçti. Aktarım geçmişim ekranı kullanıcı ve firma kapsamındaki işlem özetlerini gösterir. Ürün önizleme, kayıt ve tekrar yükleme özetleri API testinden geçti. |
| Satış ve satın alma | Teklif, tedarikçi teklif toplama, sipariş onayı, irsaliye, fatura, iade ve POS | Onaylı satış siparişinden iki kısmi sevkiyat, tekrar gönderme ve kalan stok API testinden geçti. Her sevk irsaliyesinin ayrı faturalanması, mükerrer faturanın reddi ve taslak iptali sonrasında yeniden faturalama test edildi. Teslim edilmiş irsaliye satırından kısmi iade stok ve cari bakiyeye işlenir. İade kaydından fatura taslağı oluşturulur. GİB gönderimi ve resmî belge doğrulaması açık. |
| Depo | Barkod, çoklu depo, sayım oturumu, fire ve satın alma önerileri | Çevrimdışı kuyruk firma ve kullanıcıya bağlıdır. Sayım oturumu ve stok hareketleri tek işlemde kaydedilir. Sayım geçmişi, tamamlandıktan sonra girilen geçmiş tarihli hareketlerin ürün bazında net miktarını gösterir. Tarayıcıda bağlantı kesintisi testi açık. |
| Finans | Cari risk, tahsilat planı, çek/senet, kasa, banka, hesap planı ve yevmiye | Kayıtlı TL banka satırı uygun cari tahsilat veya ödemeyle eşleştirilebilir. Kullanıcı eşleştirmeyi kaldırabilir ve hesap bazında açık tahsilat ve ödemeleri görebilir. Banka ekstresi, standart CSV biçiminde referansla tekrar kontrolü yapılarak toplu aktarılabilir. Bankaya özgü biçimler açık. |
| e-Belge | Ticari fatura ve irsaliye modelleri mevcut. Gönderim uç noktası entegratör yokken 503 döndürür ve taslağı korur. | Entegratör test ortamında gönderim, durum sorgusu, ret ve tekrar denemeyi belge bazında doğrulamak |
| Üretim ve maliyet | Mamul ve hammadde stok kartlarına bağlı reçeteler, depo bazında iş emri ve kısmi üretim | Her parti hammadde sarfı, fire ve mamul girişini birlikte kaydeder. Hammaddeye fiilî fire girilebilir. |
| Personel ve sabit kıymet | Şube sicili, izin hak edişi ve onayı, demirbaş zimmeti, amortisman fişi ve yetkili kullanıcı için aylık bordro kaydı | Onaylanan izinler tanımlı bakiyeden düşer. Bordroda girilen brüt ve kesintiden net tutar gösterilir. Mevzuata dayalı bordro hesaplaması ve otomatik izin hak edişi açık. |

İlk öncelik veri taşıma ve günlük ticaret akışlarının doğrulanmasıdır. İkinci öncelik depo sürekliliği, banka mutabakatı ve e-belgedir. Üretim, personel ve sabit kıymetler sektör bazında ele alınmalıdır. Yukarıdaki kabul ölçütleri açık işleri de içerir.

### Araştırmanın dayanakları

- DİA, cari yaşlandırma, risk ve döviz takibini birlikte sunuyor. Resmî muhasebe, personel ve demirbaş ayrı ürün kapsamları. [Çözümler](https://www.dia.com.tr/cozumler/) · [DİA Akademi](https://www.diaakademi.com/faq/moduller/)
- Logo GO Wings sipariş açığını satın alma ile ilişkilendiriyor. Logo İşbaşı Excel ile stok taşımayı destekliyor. [GO Wings broşürü](https://cdn.logo.com.tr/files/logocomtr/Uploads/Documents/logo-go-wings-tanitim-brosuru-tr.pdf) · [İşbaşı stok takibi](https://isbasi.com/stok-takibi)
- Bir toptan/perakende kullanıcısı çoklu depoya, geçmiş tarihli hareketlerin sayımla ilişkisine ve benzer isimle açılan stok kartlarına dikkat çekiyor. Bu tekil deneyim sayım regresyon senaryosu için dayanak sağlıyor. [DonanımHaber karşılaştırması](https://forum.donanimhaber.com/parasut-bizimhesap-karsilastirmasi--141932454)
- Şikayetvar'daki bildirimlerde müşteri ve tedarikçi listesi aktarımı, cari ekstre ve yoğun dönemde belge işlemlerinin aksaması anlatılıyor. Bunlar sıklığı ölçülmemiş kullanıcı beyanları. [Aktarım bildirimleri](https://www.sikayetvar.com/logo-isbasi) · [Belge işlemleri bildirimi](https://www.sikayetvar.com/logo-isbasi/logo-isbasi-modullerindeki-kesintisiz-sorunlar-ve-destek-eksikligi-is-akisini-aksatiyor)
