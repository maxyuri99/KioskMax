using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Serilog;

namespace NpsWatchdog;

public sealed class TarefaCamera
{
    public int CdPedido { get; init; }
    public int CdCamera { get; init; }
    public string DeOperacao { get; init; } = string.Empty;
    public string DeCaminho { get; init; } = string.Empty;
    public string DeConteudo { get; init; } = string.Empty;
    public string DeEndereco { get; init; } = string.Empty;
    public int NuCanal { get; init; } = 1;
    public string NmUsuario { get; init; } = string.Empty;
    public string Senha { get; init; } = string.Empty;

    public override string ToString() => $"{CdPedido} ({DeOperacao} na câmera {CdCamera})";
}

public sealed record RespostaCamera(int Status, string Texto)
{
    public bool Sucesso => Status is >= 200 and < 300;
}

public sealed record ItemCamera(string Titulo, string Caminho, int Status, string Motivo, string Conteudo);

public sealed class DadosCamera
{
    public string Modelo { get; set; } = string.Empty;
    public string Firmware { get; set; } = string.Empty;
    public string NumeroSerie { get; set; } = string.Empty;
    public string TipoAparelho { get; set; } = string.Empty;
    public string Relogio { get; set; } = string.Empty;
    public string Recurso { get; set; } = string.Empty;
    public List<string> RecursosDisponiveis { get; set; } = new();
    public string ContagemLigada { get; set; } = string.Empty;
    public bool ContagemResponde { get; set; }
    public List<ItemCamera> Itens { get; set; } = new();
}

public sealed record DesfechoCamera(bool Sucesso, string Mensagem, DadosCamera? Dados);

public sealed class ExecutorPedidosCamera
{
    private const int IntervaloPadrao = 30;
    private static readonly TimeSpan EsperaSemVinculo = TimeSpan.FromMinutes(1);

    private readonly ClienteGestaoServico _gestao;
    private int _intervaloSegundos = IntervaloPadrao;
    private string _ultimoMotivo = string.Empty;

    public ExecutorPedidosCamera(ClienteGestaoServico gestao)
    {
        _gestao = gestao;
    }

    public async Task ExecutarAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TimeSpan espera;
            try
            {
                espera = await RodadaAsync(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Erro no ciclo dos pedidos de configuração das câmeras");
                espera = TimeSpan.FromSeconds(_intervaloSegundos);
            }

            await Task.Delay(espera, ct);
        }
    }

    private async Task<TimeSpan> RodadaAsync(CancellationToken ct)
    {
        if (!_gestao.Configurado(out var motivo))
        {
            Anotar(motivo);
            return EsperaSemVinculo;
        }

        var resposta = await _gestao.ConsultarPedidosCameraAsync(ct);
        if (resposta.FalhaRede || !resposta.Sucesso || !resposta.TemDados)
        {
            Anotar($"Gestão não respondeu à consulta dos pedidos das câmeras ({resposta.Status}): {resposta.Mensagem}");
            return TimeSpan.FromSeconds(Math.Max(_intervaloSegundos, 60));
        }

        _intervaloSegundos = Math.Clamp(LeituraJson.Inteiro(resposta.Dados, "intervaloSegundos", IntervaloPadrao), 15, 3600);
        var tarefas = LerTarefas(resposta.Dados);
        Anotar(string.Empty);
        foreach (var tarefa in tarefas) await AtenderAsync(tarefa, ct);
        return TimeSpan.FromSeconds(_intervaloSegundos);
    }

    private async Task AtenderAsync(TarefaCamera tarefa, CancellationToken ct)
    {
        DesfechoCamera desfecho;
        try
        {
            using var camera = new ConfiguradorCameraHikvision(tarefa);
            desfecho = await camera.ExecutarAsync(tarefa, ct);
        }
        catch (FalhaCamera ex)
        {
            desfecho = new DesfechoCamera(false, ex.Message, null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Falha no pedido da câmera {Tarefa}", tarefa.ToString());
            desfecho = new DesfechoCamera(false, "O kiosk teve um erro ao atender o pedido. Faça um diagnóstico para conferir como a câmera ficou.", null);
        }

        Log.Information("Pedido da câmera {Tarefa}: {Mensagem}", tarefa.ToString(), desfecho.Mensagem);
        var corpo = new { sucesso = desfecho.Sucesso, mensagem = desfecho.Mensagem, dados = desfecho.Dados };
        for (var tentativa = 1; tentativa <= 3; tentativa++)
        {
            var resposta = await _gestao.InformarPedidoCameraAsync(tarefa.CdPedido, corpo, ct);
            if (resposta.Sucesso || resposta.Status is >= 400 and < 500)
            {
                if (!resposta.Sucesso)
                    Log.Warning("O Gestão recusou o resultado do pedido {Tarefa} ({Status}): {Mensagem}", tarefa.ToString(), resposta.Status, resposta.Mensagem);
                return;
            }

            await Task.Delay(TimeSpan.FromSeconds(5 * tentativa), ct);
        }

        Log.Warning("O Gestão não recebeu o resultado do pedido {Tarefa}", tarefa.ToString());
    }

    private static List<TarefaCamera> LerTarefas(JsonElement dados)
    {
        var tarefas = new List<TarefaCamera>();
        if (!dados.TryGetProperty("tarefas", out var lista) || lista.ValueKind != JsonValueKind.Array) return tarefas;
        foreach (var item in lista.EnumerateArray())
        {
            var cdPedido = LeituraJson.Inteiro(item, "cdPedido", 0);
            if (cdPedido <= 0) continue;
            tarefas.Add(new TarefaCamera
            {
                CdPedido = cdPedido,
                CdCamera = LeituraJson.Inteiro(item, "cdCamera", 0),
                DeOperacao = LeituraJson.Texto(item, "deOperacao"),
                DeCaminho = LeituraJson.Texto(item, "deCaminho"),
                DeConteudo = LeituraJson.Texto(item, "deConteudo"),
                DeEndereco = LeituraJson.Texto(item, "deEndereco"),
                NuCanal = Math.Max(1, LeituraJson.Inteiro(item, "nuCanal", 1)),
                NmUsuario = LeituraJson.Texto(item, "nmUsuario"),
                Senha = item.TryGetProperty("senha", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString() ?? string.Empty : string.Empty
            });
        }

        return tarefas;
    }

    private void Anotar(string motivo)
    {
        if (motivo == _ultimoMotivo) return;
        _ultimoMotivo = motivo;
        if (motivo.Length > 0) Log.Information("{Motivo}", motivo);
    }
}

public sealed class ConfiguradorCameraHikvision : IDisposable
{
    private static readonly TimeSpan TempoLimite = TimeSpan.FromSeconds(15);

    private readonly HttpClient _http;
    private readonly string _base;
    private readonly string _endereco;
    private readonly string _canal;

    public ConfiguradorCameraHikvision(TarefaCamera tarefa)
    {
        _endereco = tarefa.DeEndereco;
        _base = ContagemHikvision.EnderecoBase(tarefa.DeEndereco);
        _canal = $"/ISAPI/System/Video/inputs/channels/{tarefa.NuCanal}";
        var uri = new Uri(_base);
        var handler = new HttpClientHandler
        {
            Credentials = new CredentialCache { { uri, "Digest", new NetworkCredential(tarefa.NmUsuario, tarefa.Senha) } },
            UseProxy = false,
            AllowAutoRedirect = false,
            ServerCertificateCustomValidationCallback = (requisicao, _, _, erros) =>
                erros == SslPolicyErrors.None
                || string.Equals(requisicao.RequestUri?.Host, uri.Host, StringComparison.OrdinalIgnoreCase)
        };
        _http = new HttpClient(handler) { Timeout = TempoLimite };
        _http.DefaultRequestHeaders.ExpectContinue = false;
    }

    public Task<DesfechoCamera> ExecutarAsync(TarefaCamera tarefa, CancellationToken ct) => tarefa.DeOperacao switch
    {
        "DIAGNOSTICAR" => DiagnosticarAsync(ct),
        "LER" => LerAsync(tarefa.DeCaminho, ct),
        "GRAVAR" => GravarAsync(tarefa.DeCaminho, tarefa.DeConteudo, ct),
        "LIGAR_CONTAGEM" => LigarContagemAsync(ct),
        "TROCAR_RECURSO" => TrocarRecursoAsync(tarefa.DeConteudo, ct),
        "REINICIAR" => ReiniciarAsync(ct),
        _ => throw new FalhaCamera($"O kiosk não conhece a operação {tarefa.DeOperacao}. Atualize o KioskMax.")
    };

    private async Task<DesfechoCamera> DiagnosticarAsync(CancellationToken ct)
    {
        var dados = new DadosCamera();
        var acesso = await ConsultarAsync(dados, "Acesso do usuário", "/ISAPI/Security/userCheck", ct);
        if (RespostasHikvision.AcessoRecusado(acesso))
            return new DesfechoCamera(true, RespostasHikvision.MotivoAcesso(acesso.Texto), dados);

        var aparelho = await ConsultarAsync(dados, "Identificação da câmera", "/ISAPI/System/deviceInfo", ct);
        if (aparelho.Status == 401)
            return new DesfechoCamera(true, RespostasHikvision.MotivoAcesso(aparelho.Texto), dados);
        dados.Modelo = RespostasHikvision.Valor(aparelho, "model");
        dados.Firmware = string.Join(" ", new[] { RespostasHikvision.Valor(aparelho, "firmwareVersion"), RespostasHikvision.Valor(aparelho, "firmwareReleasedDate") }.Where(v => v.Length > 0));
        dados.NumeroSerie = RespostasHikvision.Valor(aparelho, "serialNumber");
        dados.TipoAparelho = RespostasHikvision.Valor(aparelho, "deviceType");

        dados.Relogio = RespostasHikvision.Valor(await ConsultarAsync(dados, "Relógio", "/ISAPI/System/time", ct), "localTime");
        await ConsultarAsync(dados, "Funções da câmera", "/ISAPI/System/capabilities", ct);
        await ConsultarAsync(dados, "Funções inteligentes do canal", _canal.Replace("System/Video/inputs", "Intelligent") + "/capabilities", ct);
        dados.Recurso = RespostasHikvision.Valor(await ConsultarAsync(dados, "Função inteligente em uso", _canal + "/VCAResource", ct), "type");
        dados.RecursosDisponiveis = RespostasHikvision.Opcoes(await ConsultarAsync(dados, "Funções inteligentes disponíveis", _canal + "/VCAResource/capabilities", ct), "type");
        dados.ContagemLigada = RespostasHikvision.Valor(await ConsultarAsync(dados, "Configuração da contagem", _canal + "/counting", ct), "enabled");

        var busca = await EnviarAsync(HttpMethod.Post, _canal + "/counting/search", ContagemHikvision.CorpoBusca(DateOnly.FromDateTime(DateTime.Now)), ct);
        Guardar(dados, "Leitura da contagem de hoje", _canal + "/counting/search", busca);
        dados.ContagemResponde = busca.Sucesso && RespostasHikvision.TemElemento(busca.Texto, "matchElement");
        return new DesfechoCamera(true, RespostasHikvision.Conclusao(dados, busca), dados);
    }

    private async Task<DesfechoCamera> LerAsync(string caminho, CancellationToken ct)
    {
        if (!RespostasHikvision.PodeLer(caminho)) throw new FalhaCamera("Esta configuração não pode ser lida pelo Gestão.");
        var dados = new DadosCamera();
        var resposta = await ConsultarAsync(dados, "Configuração lida", caminho, ct);
        return new DesfechoCamera(resposta.Sucesso, resposta.Sucesso ? "Configuração lida da câmera." : RespostasHikvision.Recusa(resposta), dados);
    }

    private async Task<DesfechoCamera> GravarAsync(string caminho, string conteudo, CancellationToken ct)
    {
        if (!RespostasHikvision.PodeGravar(caminho)) throw new FalhaCamera("Esta configuração não pode ser alterada pelo Gestão.");
        if (RespostasHikvision.Raiz(conteudo) is null) throw new FalhaCamera("O conteúdo não é um XML válido. Nada foi alterado.");
        if (conteudo.Contains(RespostasHikvision.Oculto, StringComparison.Ordinal))
            throw new FalhaCamera("A configuração tem uma senha oculta e não pode ser gravada pelo Gestão. Nada foi alterado.");
        return await SubstituirAsync(caminho, _ => conteudo, ct);
    }

    private Task<DesfechoCamera> LigarContagemAsync(CancellationToken ct) =>
        SubstituirAsync(_canal + "/counting", atual => RespostasHikvision.Trocar(atual, "enabled", "true")
            ?? throw new FalhaCamera("A câmera não usa a opção comum de ligar a contagem. Faça um diagnóstico e confira a função inteligente em uso. Nada foi alterado."), ct);

    private async Task<DesfechoCamera> TrocarRecursoAsync(string recurso, CancellationToken ct)
    {
        var opcoes = await EnviarAsync(HttpMethod.Get, _canal + "/VCAResource/capabilities", null, ct);
        if (!opcoes.Sucesso) throw new FalhaCamera("A câmera não informou as funções que aceita. Nada foi alterado. " + RespostasHikvision.Recusa(opcoes));
        if (!RespostasHikvision.Opcoes(opcoes, "type").Contains(recurso, StringComparer.Ordinal))
            throw new FalhaCamera($"Esta câmera não oferece a função \"{recurso}\". Nada foi alterado.");
        return await SubstituirAsync(_canal + "/VCAResource", atual => RespostasHikvision.Trocar(atual, "type", recurso)
            ?? throw new FalhaCamera("A câmera devolveu a função em uso num formato que não foi entendido. Nada foi alterado."), ct);
    }

    private async Task<DesfechoCamera> ReiniciarAsync(CancellationToken ct)
    {
        var resposta = await EnviarAsync(HttpMethod.Put, "/ISAPI/System/reboot", string.Empty, ct);
        return RespostasHikvision.Aceita(resposta)
            ? new DesfechoCamera(true, "A câmera aceitou reiniciar. Espere uns 2 minutos e faça um diagnóstico.", null)
            : new DesfechoCamera(false, RespostasHikvision.Recusa(resposta), null);
    }

    private async Task<DesfechoCamera> SubstituirAsync(string caminho, Func<string, string> montar, CancellationToken ct)
    {
        var dados = new DadosCamera();
        var anterior = await ConsultarAsync(dados, "Antes da alteração", caminho, ct);
        if (!anterior.Sucesso)
            return new DesfechoCamera(false, "Nada foi alterado: não foi possível ler a configuração atual. " + RespostasHikvision.Recusa(anterior), dados);

        var envio = await EnviarAsync(HttpMethod.Put, caminho, montar(anterior.Texto), ct);
        Guardar(dados, "Resposta da câmera", caminho, envio);
        if (!RespostasHikvision.Aceita(envio)) return new DesfechoCamera(false, RespostasHikvision.Recusa(envio), dados);

        var mensagem = RespostasHikvision.PedeReinicio(envio.Texto)
            ? "A câmera aceitou a alteração, mas ela só vale depois de reiniciar a câmera."
            : "A câmera aceitou a alteração. Faça um diagnóstico para conferir.";
        try
        {
            await ConsultarAsync(dados, "Depois da alteração", caminho, ct);
        }
        catch (FalhaCamera ex)
        {
            mensagem += " Não foi possível reler a configuração agora: " + ex.Message;
        }

        return new DesfechoCamera(true, mensagem, dados);
    }

    private async Task<RespostaCamera> ConsultarAsync(DadosCamera dados, string titulo, string caminho, CancellationToken ct)
    {
        var resposta = await EnviarAsync(HttpMethod.Get, caminho, null, ct);
        Guardar(dados, titulo, caminho, resposta);
        return resposta;
    }

    private static void Guardar(DadosCamera dados, string titulo, string caminho, RespostaCamera resposta) =>
        dados.Itens.Add(new ItemCamera(titulo, caminho, resposta.Status, RespostasHikvision.SubCodigo(resposta.Texto), RespostasHikvision.Limpar(resposta.Texto)));

    private async Task<RespostaCamera> EnviarAsync(HttpMethod metodo, string caminho, string? corpo, CancellationToken ct)
    {
        try
        {
            using var requisicao = new HttpRequestMessage(metodo, _base + caminho);
            if (corpo is not null) requisicao.Content = new StringContent(corpo, Encoding.UTF8, "application/xml");
            using var resposta = await _http.SendAsync(requisicao, ct);
            return new RespostaCamera((int)resposta.StatusCode, await resposta.Content.ReadAsStringAsync(ct));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (TaskCanceledException)
        {
            throw new FalhaCamera($"Câmera não respondeu em {_endereco} (tempo esgotado).");
        }
        catch (HttpRequestException)
        {
            throw new FalhaCamera($"Câmera não respondeu em {_endereco} (sem conexão).");
        }
    }

    public void Dispose() => _http.Dispose();
}

public static class RespostasHikvision
{
    public const string Oculto = "[oculto]";
    private const int TamanhoMaximoConteudo = 20000;

    private static readonly Regex Caminho = new(@"^/ISAPI(/[A-Za-z0-9_\-]+)+(\?format=json)?$", RegexOptions.CultureInvariant);
    private static readonly Regex Senhas = new(
        @"(<(?:\w+:)?(?<nome>\w*(?:password|passwd|secret|passphrase|sharedKey|privateKey|token)\w*)(?:\s[^>]*)?>)[^<]+(</)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex SenhasJson = new(
        "(\"\\w*(?:password|passwd|secret|passphrase|sharedKey|privateKey|token)\\w*\"\\s*:\\s*)\"[^\"]*\"",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly string[] PrefixosLeitura =
    {
        "/ISAPI/System/Video/", "/ISAPI/Smart/", "/ISAPI/Intelligent/", "/ISAPI/Image/", "/ISAPI/Streaming/channels",
        "/ISAPI/Event/", "/ISAPI/System/deviceInfo", "/ISAPI/System/capabilities", "/ISAPI/System/time", "/ISAPI/System/status"
    };

    private static readonly string[] PrefixosGravacao =
    {
        "/ISAPI/System/Video/inputs/channels/", "/ISAPI/Smart/", "/ISAPI/Intelligent/channels/", "/ISAPI/Image/channels/"
    };

    public static bool PodeLer(string caminho) => Permitido(caminho, PrefixosLeitura);

    public static bool PodeGravar(string caminho) => !caminho.Contains('?') && Permitido(caminho, PrefixosGravacao);

    private static bool Permitido(string caminho, IEnumerable<string> prefixos) =>
        caminho.Length <= 300 && Caminho.IsMatch(caminho)
        && !caminho.Contains("FDLib", StringComparison.OrdinalIgnoreCase)
        && !caminho.Contains("reset", StringComparison.OrdinalIgnoreCase)
        && !caminho.Contains("alertStream", StringComparison.OrdinalIgnoreCase)
        && prefixos.Any(p => caminho.StartsWith(p, StringComparison.Ordinal));

    public static XElement? Raiz(string xml)
    {
        try
        {
            return XDocument.Parse(xml).Root;
        }
        catch (System.Xml.XmlException)
        {
            return null;
        }
    }

    public static bool TemElemento(string xml, string nome) =>
        Raiz(xml)?.Descendants().Any(e => e.Name.LocalName == nome) ?? false;

    private static string Direto(string xml, string nome) =>
        Raiz(xml)?.Elements().FirstOrDefault(e => e.Name.LocalName == nome)?.Value.Trim() ?? string.Empty;

    public static string Valor(RespostaCamera resposta, string nome) => resposta.Sucesso ? Direto(resposta.Texto, nome) : string.Empty;

    public static List<string> Opcoes(RespostaCamera resposta, string nome)
    {
        if (!resposta.Sucesso) return new List<string>();
        var opcoes = Raiz(resposta.Texto)?.Elements().FirstOrDefault(e => e.Name.LocalName == nome)?.Attribute("opt")?.Value ?? string.Empty;
        return opcoes.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct().ToList();
    }

    public static string? Trocar(string xml, string nome, string valor)
    {
        var raiz = Raiz(xml);
        var elemento = raiz?.Elements().FirstOrDefault(e => e.Name.LocalName == nome);
        if (raiz is null || elemento is null) return null;
        elemento.Value = valor;
        return "<?xml version=\"1.0\" encoding=\"UTF-8\"?>" + raiz.ToString(SaveOptions.DisableFormatting);
    }

    public static string SubCodigo(string xml) => Direto(xml, "subStatusCode");

    public static bool PedeReinicio(string xml) =>
        Direto(xml, "statusCode") == "7" || string.Equals(SubCodigo(xml), "rebootRequired", StringComparison.OrdinalIgnoreCase);

    public static bool Aceita(RespostaCamera resposta)
    {
        if (PedeReinicio(resposta.Texto)) return true;
        return resposta.Sucesso && Direto(resposta.Texto, "statusCode") is ("" or "0" or "1");
    }

    public static bool AcessoRecusado(RespostaCamera resposta) =>
        resposta.Status == 401 || (resposta.Sucesso && Direto(resposta.Texto, "statusValue") == "401");

    public static string MotivoAcesso(string xml)
    {
        if (string.Equals(Direto(xml, "isActivated"), "false", StringComparison.OrdinalIgnoreCase)
            || string.Equals(SubCodigo(xml), "notActivated", StringComparison.OrdinalIgnoreCase))
            return "A câmera ou o usuário ainda não foi ativado. Entre uma vez pela página da câmera para ativar.";

        if (string.Equals(Direto(xml, "lockStatus"), "locked", StringComparison.OrdinalIgnoreCase)
            || string.Equals(Direto(xml, "lockStatus"), "lock", StringComparison.OrdinalIgnoreCase))
        {
            var espera = int.TryParse(Direto(xml, "unlockTime"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var segundos) && segundos > 0
                ? $" Libera em {Math.Ceiling(segundos / 60.0)} min."
                : string.Empty;
            return $"A câmera bloqueou este acesso por tentativas com senha errada.{espera} Desative a câmera no Gestão, espere liberar e corrija o usuário e a senha antes de reativar.";
        }

        var restantes = new[] { "retryLoginTime", "retryTimes" }.Select(n => Direto(xml, n)).FirstOrDefault(v => v.Length > 0);
        return "Usuário ou senha recusados pela câmera (401). Confira também se o endereço é mesmo o desta câmera."
               + (restantes is null ? string.Empty : $" Restam {restantes} tentativa(s) antes do bloqueio.");
    }

    public static string Recusa(RespostaCamera resposta)
    {
        var codigo = SubCodigo(resposta.Texto);
        var detalhe = codigo.Length > 0 ? $" [{resposta.Status}, {codigo}]" : $" [{resposta.Status}]";
        if (resposta.Status == 401) return MotivoAcesso(resposta.Texto);
        return codigo.ToLowerInvariant() switch
        {
            "notsupport" => "A câmera diz que esta função não é suportada ou não está disponível na função inteligente em uso." + detalhe,
            "lowprivilege" => "O usuário da câmera não tem permissão para isto." + detalhe,
            "badauthorization" => "A câmera recusou a autenticação para isto." + detalhe,
            "notactivated" => "A câmera ainda não foi ativada." + detalhe,
            "invalidoperation" => "A câmera recusou a operação na configuração atual. Pode ser a função inteligente em uso ou a permissão do usuário." + detalhe,
            _ => resposta.Status switch
            {
                403 => "A câmera recusou o pedido sem dizer se é permissão ou função desligada." + detalhe,
                404 => "A câmera não tem este recurso." + detalhe,
                _ => "A câmera recusou o pedido." + detalhe
            }
        };
    }

    public static string Conclusao(DadosCamera dados, RespostaCamera busca)
    {
        if (dados.ContagemResponde) return "A contagem de pessoas responde normalmente.";
        var recurso = dados.Recurso.Length > 0 ? $" Função inteligente em uso: {dados.Recurso}." : string.Empty;
        if (busca.Sucesso)
            return "A câmera aceitou a consulta, mas não devolveu nenhuma hora de contagem." + recurso;
        if (string.Equals(dados.ContagemLigada, "false", StringComparison.OrdinalIgnoreCase))
            return "A contagem de pessoas está desligada na câmera." + recurso + " " + Recusa(busca);
        return "A contagem não respondeu. " + Recusa(busca) + recurso;
    }

    public static string Limpar(string texto)
    {
        var limpo = SenhasJson.Replace(Senhas.Replace(texto, "$1" + Oculto + "$2"), "$1\"" + Oculto + "\"");
        return limpo.Length > TamanhoMaximoConteudo ? limpo[..TamanhoMaximoConteudo] : limpo;
    }
}
