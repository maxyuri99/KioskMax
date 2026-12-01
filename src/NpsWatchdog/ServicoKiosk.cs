using Microsoft.Extensions.Hosting;
using Serilog;

namespace NpsWatchdog;

public sealed class ServicoKiosk : BackgroundService
{
    private static readonly TimeSpan EsperaInicial = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan Intervalo = TimeSpan.FromMinutes(1);

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        Log.Information("Serviço do KioskMax {Versao} iniciado", AtualizacaoKiosk.VersaoAtual);
        using var gestao = new ClienteGestaoServico();
        using var baixador = new Baixador();
        var remoto = new AcessoRemoto(gestao, baixador);
        var atualizacao = new AtualizacaoKiosk(gestao, baixador);
        var cameras = new ColetorCameras(gestao);
        var precos = new GeradorPrecosLeitora(gestao);
        var rostos = new ExecutorRostos(gestao);
        var pedidosCamera = new ExecutorPedidosCamera(gestao);
        Task? coleta = null;
        Task? geracao = null;
        Task? cadastroRostos = null;
        Task? configuracaoCameras = null;

        try
        {
            await Task.Delay(EsperaInicial, ct);
            coleta = Task.Run(() => cameras.ExecutarAsync(ct), ct);
            geracao = Task.Run(() => precos.ExecutarAsync(ct), ct);
            cadastroRostos = Task.Run(() => rostos.ExecutarAsync(ct), ct);
            configuracaoCameras = Task.Run(() => pedidosCamera.ExecutarAsync(ct), ct);
            while (!ct.IsCancellationRequested)
            {
                await ExecutarAsync("acesso remoto", remoto.ExecutarAsync, ct);
                await ExecutarAsync("atualização do KioskMax", atualizacao.ExecutarAsync, ct);
                await Task.Delay(Intervalo, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }

        foreach (var tarefa in new[] { coleta, geracao, cadastroRostos, configuracaoCameras })
        {
            if (tarefa == null) continue;
            try
            {
                await tarefa;
            }
            catch (OperationCanceledException)
            {
            }
        }

        Log.Information("Serviço do KioskMax encerrado");
    }

    private static async Task ExecutarAsync(string nome, Func<CancellationToken, Task> tarefa, CancellationToken ct)
    {
        try
        {
            await tarefa(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Erro no ciclo do serviço do KioskMax ({Tarefa})", nome);
        }
    }
}
