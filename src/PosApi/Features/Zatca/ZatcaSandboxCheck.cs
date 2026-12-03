using System.Data.Common;
using PosApi.Data;
using PosApi.Data.Providers;
using SqlKata.Execution;

namespace PosApi.Features.Zatca;

/// <summary>
/// "dotnet PosApi.dll --zatca-sandbox-check": the whole ZATCA journey against ZATCA's real developer portal
/// (OTP 123345): key and CSR → compliance certificate → the six compliance checks → production certificate →
/// report three simplified invoices (chained) and clear one standard invoice. Prints each step; exit code 0 only
/// when every step passed. Run by the "ZATCA sandbox" GitHub workflow (this server's network can reach ZATCA).
/// </summary>
public static class ZatcaSandboxCheck
{
    private sealed class NoDb : IDb
    {
        public IDatabaseProvider Provider => throw new InvalidOperationException("No database in the sandbox check.");
        public Task<DbConnection> OpenAsync(CancellationToken ct) => throw new InvalidOperationException("No database in the sandbox check.");
        public QueryFactory Query(DbConnection connection) => throw new InvalidOperationException("No database in the sandbox check.");
        public Task<T> InTransactionAsync<T>(Func<DbConnection, DbTransaction, Task<T>> work, CancellationToken ct) => throw new InvalidOperationException("No database in the sandbox check.");
    }

    public static async Task<int> RunAsync(IConfiguration config, string environment = "sandbox", string otp = "123345")
    {
        using var factory = LoggerFactory.Create(b => b.AddSimpleConsole().SetMinimumLevel(LogLevel.Error));
        var client = new ZatcaClient(new NoDb(), config, factory.CreateLogger<ZatcaClient>());
        var failures = 0;
        void Step(string name, ZAnswer a)
        {
            if (!a.Ok) failures++;
            Console.WriteLine($"{(a.Ok ? "PASS" : "FAIL")} {name}: HTTP {a.Http} — {a.MessageEn}");
            foreach (var w in a.Warnings) Console.WriteLine($"     warning: {w}");
            foreach (var e in a.Errors) Console.WriteLine($"     error: {e}");
        }
        var log = new ZatcaClient.LogContext(null, null, null, "csid", environment, "sandbox-check");
        Console.WriteLine($"ZATCA {environment}: {client.BaseUrl(environment)}");

        var profile = new ZatcaDetails
        {
            SellerNameAr = "مؤسسة نزاد التجريبية", SellerNameEn = "Nazad Test Est", VatNumber = "399999999900003", CrNumber = "1010010000",
            BuildingNumber = "2322", Street = "Prince Sultan", District = "Al-Murabba", City = "Riyadh", PostalCode = "23333",
            BranchName = "Riyadh Branch", Industry = "Restaurant", DeviceName = "Main counter",
            DeviceSerial = $"1-Nazad|2-POS|3-{Guid.NewGuid()}", InvoiceTypes = "1100",
        };
        var (key, csr) = ZatcaOnboarding.CreateCsr(profile, environment);
        var csid = await client.ComplianceCsidAsync(environment, csr, otp, log, CancellationToken.None);
        Step("Compliance certificate (CSID)", csid);
        if (!csid.Ok) return 1;
        var token = csid.Body!["binarySecurityToken"]!.ToString();
        var secret = csid.Body["secret"]!.ToString();
        var cert = ZCertificate.FromToken(token);
        Console.WriteLine($"     certificate: {cert.Subject} · issuer {cert.IssuerName} · until {cert.NotAfterUtc:yyyy-MM-dd}");

        var seller = new ZParty
        {
            Name = profile.SellerNameAr, VatNumber = profile.VatNumber, OtherId = profile.CrNumber, Street = profile.Street,
            BuildingNumber = profile.BuildingNumber, District = profile.District, City = profile.City, PostalCode = profile.PostalCode,
        };
        long icv = 1; var pih = ZatcaSigner.GenesisPih;
        var docs = ZatcaSamples.ComplianceSet(seller, "1100", ZatcaService.Riyadh(DateTime.UtcNow.AddMinutes(-2)), ref icv, ref pih, cert, key, out var signed);
        for (var i = 0; i < docs.Count; i++)
            Step($"Compliance check · {docs[i].Name}", await client.ComplianceCheckAsync(environment, (token, secret), signed[i], docs[i].Doc.Uuid, log with { Action = "check" }, CancellationToken.None));

        var prod = await client.ProductionCsidAsync(environment, (token, secret), csid.Body["requestID"]!.ToString(), log with { Action = "production" }, CancellationToken.None);
        Step("Production certificate", prod);
        if (!prod.Ok) return 1;
        var pToken = prod.Body!["binarySecurityToken"]!.ToString();
        var pSecret = prod.Body["secret"]!.ToString();
        var pCert = ZCertificate.FromToken(pToken);

        /* Real reporting with the production certificate: three chained simplified invoices, one standard (clearance). */
        icv = 1; pih = ZatcaSigner.GenesisPih;
        var all = ZatcaSamples.All(null).ToDictionary(x => x.Name, x => x.Make);
        foreach (var name in new[] { "01_simplified_cash", "02_simplified_card_discount_weight", "03_simplified_rounding", "07_standard_invoice" })
        {
            var doc = all[name](icv, pih, ZatcaService.Riyadh(DateTime.UtcNow.AddMinutes(-1)), seller) with { Number = $"SBX-{icv}-{DateTime.UtcNow:HHmmss}" };
            var s = ZatcaSigner.Sign(doc, pCert, key);
            var answer = doc.Simplified
                ? await client.ReportAsync(environment, (pToken, pSecret), s.Xml, s.Hash, doc.Uuid, log with { Action = "report" }, CancellationToken.None)
                : await client.ClearAsync(environment, (pToken, pSecret), s.Xml, s.Hash, doc.Uuid, log with { Action = "clear" }, CancellationToken.None);
            Step($"{(doc.Simplified ? "Report" : "Clear")} · {name} (ICV {icv})", answer);
            pih = s.Hash; icv++;
        }
        Console.WriteLine(failures == 0 ? "\nAll ZATCA steps passed." : $"\n{failures} step(s) failed.");
        return failures == 0 ? 0 : 1;
    }
}
