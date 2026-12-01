using Jogeoai.Api.Controllers;
using Jogeoai.Application;
using Jogeoai.Domain;
using Jogeoai.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using MySqlConnector;
using static Jogeoai.Tests.AppDailyReportSqlTests;

namespace Jogeoai.Tests;

public sealed partial class AppChannelMigrationTests
{
    [AppChannelMySqlFact]
    public Task Missing053Returns503OnlyOnDependentActionsAndTheExistingCredentialSurvivesMigration()
        => AppSiteTargetsSqlTests.IsolatedAsync(async (cs, seedTenant) =>
        {
            var db = IsolatedDb.Open();
            // A running API is restarted after rollback. Give this simulated 052 process its own positive-probe cache identity.
            var isolated = new MySqlConnectionStringBuilder(cs);
            isolated.Server = isolated.Server switch
            {
                "127.0.0.1" => "localhost",
                "localhost" => "127.0.0.1",
                var host => $"{host},{host}",
            };
            const string identity = "SELECT CONCAT(@@server_uuid, '/', DATABASE());";
            Assert.Equal(await db.TextAsync(identity), await AppCycleRunSqlTests.RowAsync(isolated.ConnectionString, identity));
            var pool = new AppLeaseSqlTests.Pool(isolated.ConnectionString);
            var tenant = await seedTenant();
            var ops = BuildOps(pool, tenant);
            var node = "legacy-" + Guid.NewGuid().ToString("N");
            var binding = Guid.NewGuid();
            const string device = "AI_Apps_4KB";
            var priorDispatch = await db.TextAsync("SELECT COALESCE(DATE_FORMAT(last_dispatched_at, '%Y-%m-%d %H:%i:%s.%f'), '') FROM collector_app_platform_states WHERE platform_code='doubao';");
            try
            {
                var credential = await ops.Pool.RegisterNodeAsync(node, null);
                Assert.Equal(new AppNodeIdentity(node, AppNodeStatus.Active), await ops.Pool.AuthenticateNodeAsync(credential.Token));
                await db.ExecAsync("""
                    INSERT INTO collector_app_bindings (id, node_id, device_id, platform_code, account_label, app_package, approved_at, created_at, updated_at)
                    VALUES (UUID_TO_BIN(@id), @node, @device, 'doubao', @node, 'pkg.doubao', UTC_TIMESTAMP(6), UTC_TIMESTAMP(6), UTC_TIMESTAMP(6));
                    """, ("@id", binding), ("@node", node), ("@device", device));
                await AppLeaseSqlTests.CycleAsync(AppCycleRunSqlTests.Build(cs, tenant), "升级兼容", 1, "doubao");
                var context = new DefaultHttpContext();
                context.Request.Headers.Authorization = "Bearer " + credential.Token;
                var collector = new AppCollectorController(ops.Pool) { ControllerContext = new() { HttpContext = context } };
                var task = Assert.IsType<AppTaskResponse>(Ok(await collector.Lease(new(node, binding.ToString(), 60, "device-v1", true), default)).Task);
                Ok(await collector.Heartbeat(new(node, task.Id.ToString(), task.LeaseVersion, 120), default));

                var result = AppResultContractTests.Request(node) with { TaskId = task.Id.ToString(), LeaseVersion = task.LeaseVersion };
                var research = StudioFakes.Of<IResearchStore>((method, _) => method == nameof(IResearchStore.IsSystemAdministratorAsync)
                    ? Task.FromResult(true) : throw new InvalidOperationException(method));
                var terminal = new AppCollectorTerminalAdminController(ops.Pool, research) { ControllerContext = ops.Controller.ControllerContext };
                var devices = new AppCollectorDeviceAdminController(ops.Pool, research) { ControllerContext = ops.Controller.ControllerContext };
                var activation = new AppCollectorActivationController(ops.Pool) { ControllerContext = new() { HttpContext = new DefaultHttpContext() } };
                ActionResult?[] unavailable =
                [
                    (await collector.ReportBindings(new(node, "legacy-rev", []), default)).Result,
                    (await collector.Sent(new(node, binding.ToString(), task.Id.ToString(), task.LeaseVersion, result.SentAt), default)).Result,
                    (await collector.Result(result, default)).Result,
                    (await collector.Failure(new(node, binding.ToString(), "device_offline", "probe"), default)).Result,
                    (await activation.Activate(new("01234-56789-ABCDE", Guid.NewGuid().ToString("N")), default)).Result,
                    (await ops.Controller.ListNodes(default)).Result,
                    (await devices.ListDevices(null, null, default)).Result,
                    (await terminal.Enroll(new(node), default)).Result,
                    (await terminal.Reauthorize(node, new(), default)).Result,
                    (await terminal.ListCodes(null, null, 50, default)).Result,
                    (await terminal.RevokeCode(Guid.NewGuid(), default)).Result,
                    (await terminal.Rename(node, new("升级兼容"), default)).Result,
                    (await terminal.RevokeCredential(node, default)).Result,
                ];
                foreach (var response in unavailable) AppCollectorContractTests.AssertError(response, 503, AppChannelSchema.NotMigratedCode);

                await db.RunFileAsync(EnrollmentMigration);
                Assert.Equal(new AppNodeIdentity(node, AppNodeStatus.Active), await ops.Pool.AuthenticateNodeAsync(credential.Token));
                var accepted = Ok(await collector.Result(result, default));
                Assert.Equal((CollectorResultDisposition.Accepted, task.CheckId), (accepted.Disposition, accepted.SampleId));
                Assert.Equal("captured|10.000|1|0", await AppCreditSqlTests.ItemAsync(pool, task.CheckId));
            }
            finally
            {
                await db.RunFileAsync(EnrollmentRollback);
                // IsolatedAsync cleans the tenant's work. Node-level records and the shared dispatch clock belong to this fixture.
                await db.ExecAsync("""
                    DELETE FROM collector_app_device_attempts WHERE node_id=@node;
                    DELETE FROM collector_app_bindings WHERE node_id=@node;
                    DELETE FROM collector_app_events WHERE node_id=@node;
                    DELETE FROM collector_app_nodes WHERE node_id=@node;
                    UPDATE collector_app_platform_states SET last_dispatched_at=NULLIF(@prior,'') WHERE platform_code='doubao';
                    """, ("@node", node), ("@prior", priorDispatch));
            }
        });
}
