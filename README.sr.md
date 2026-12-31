# TCM LAS / LAZ

Čitač LAS i LAZ oblaka tačaka u čistom C#-u. Bez drugih biblioteka.

Deo je programa [TCM CAD](https://www.tcmroads.com), objavljen da drugi mogu da ga koriste, čitaju i dopunjuju.
[In English](README.md)

- LAS i LAZ, svi formati tačaka 0–10, dodatni bajtovi i podaci o talasu.
- LAZ sa delovima stalne ili promenljive dužine, ili kao jedan tok, sa tabelom delova ili bez nje.
- Tačke se čitaju redom, pa veličina fajla ne utiče na memoriju.
- Raspakuje LAZ u LAS.
- Oštećen fajl se odbija uz poruku.

## Upotreba

```csharp
using TcmCad.PointClouds;

using var file = new LasFile("teren.laz");
Console.WriteLine($"{file.Count} tačaka, format {file.Format}");

foreach (var p in file.Points())
    if (p.Classification == 2)
        Console.WriteLine($"{p.X} {p.Y} {p.Z}");

LasFile.Decompress("teren.laz", "teren.las");
```

- `Points()` daje koordinate, intenzitet, klasu, odjeke, GPS vreme i boju.
- `Next()` daje bajtove svakog zapisa, za sva ostala polja.
- `new LasFile(path, LazFields.Shown)` raspakuje samo koordinate, intenzitet, klasu i boju. To je brže za LAZ sa formatima
  tačaka 6–10.
- Oštećen ili nepodržan fajl daje `InvalidOperationException`.

Proba iz komandne linije:

```
dotnet run -c Release --project samples/LasInfo -- teren.laz
```

## Prevođenje i testovi

Potreban je .NET 10 SDK.

```
dotnet run -c Release --project tests/TcmCad.PointClouds.Tests
```

## Šta nije podržano

- Upis LAZ fajla.
- LAZ koji je upisao vrlo star program (verzija sažimanja 1). Takav fajl treba ponovo snimiti novijim programom.
- Koordinatni sistemi: zapisi se čuvaju pri raspakivanju, ali se ne tumače.

## Izvori

Čitač je napisan prema opisu „LAZ Specification 1.4“, revizija R1, izdavača LAStools LiDAR Processing - rapidlasso GmbH. Isti
tekst je [OGC standard 24-070r1](https://docs.ogc.org/cs/24-070r1/24-070r1.pdf). Kod drugih biblioteka nije korišćen. Projekat
nije povezan sa izdavačem niti ga je izdavač odobrio.

## Saradnja

Prijave grešaka i izmene su dobrodošle, vidi [CONTRIBUTING.md](CONTRIBUTING.md). Najkorisniji su fajlovi koji ne mogu da se
otvore. Šaljite samo fajlove koje smete da delite, najbolje skraćene na nekoliko tačaka.

## Licenca

[Mozilla Public License 2.0](LICENSE). Biblioteka sme da se koristi u svakom programu, i u komercijalnom i zatvorenom. Ko izmeni
ove fajlove i deli ih dalje, mora da ih ostavi dostupnim pod istom licencom.
