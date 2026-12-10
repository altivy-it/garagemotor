using Microsoft.AspNetCore.Http;

namespace GarageMotor.Api.Infrastructure;

public static class ProblemResponses
{
    private static readonly Dictionary<int, (string Title, string Detail)> Messages =
        new Dictionary<int, (string Title, string Detail)>
        {
            [400] = ("Requisição inválida", "Confira os dados enviados."),
            [401] = ("Sessão necessária", "Autentique-se para continuar."),
            [403] = ("Ação não permitida", "Você não pode executar esta ação."),
            [404] = ("Recurso não encontrado", "O recurso solicitado não está disponível."),
            [405] = ("Método não permitido", "Esta operação não aceita o método usado."),
            [409] = ("Conflito", "Os dados foram alterados ou a operação conflita com o estado atual."),
            [410] = ("Recurso expirado", "O recurso não está mais disponível."),
            [413] = ("Conteúdo muito grande", "O conteúdo excede o limite permitido."),
            [415] = ("Tipo de conteúdo não aceito", "O formato enviado não é aceito."),
            [422] = ("Regra não atendida", "Os dados não atendem às regras desta operação."),
            [429] = ("Limite de tentativas atingido", "Tente novamente mais tarde."),
            [503] = ("Serviço temporariamente indisponível", "Tente novamente mais tarde."),
        };

    public static bool IsPublicStatus(int statusCode) => Messages.ContainsKey(statusCode);

    /// <summary>Regras de domínio (422) que o cliente precisa distinguir para orientar a correção.</summary>
    public static readonly (string Type, string Title, string Detail) OdometerOutOfSequence = (
        "urn:garagemotor:problem:odometer-out-of-sequence",
        "Leitura fora de sequência",
        "O odômetro não acompanha a ordem das datas deste veículo. Corrija a leitura ou informe uma justificativa.");

    public static readonly (string Type, string Title, string Detail) HomeTariffMissing = (
        "urn:garagemotor:problem:home-tariff-missing",
        "Sem tarifa doméstica vigente",
        "Não há tarifa doméstica vigente na data da recarga. Cadastre a tarifa ou registre a recarga como pública.");

    public static IResult Create(HttpContext context, int statusCode)
    {
        if (!Messages.TryGetValue(statusCode, out var message))
        {
            throw new ArgumentOutOfRangeException(nameof(statusCode), "Status is not a public problem response.");
        }

        return Create(context, statusCode, "about:blank", message.Title, message.Detail);
    }

    /// <summary>Problema com tipo próprio e texto fixo do servidor, sem dados da requisição.</summary>
    public static IResult Create(HttpContext context, int statusCode, string type, string title, string detail)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (!Messages.ContainsKey(statusCode))
        {
            throw new ArgumentOutOfRangeException(nameof(statusCode), "Status is not a public problem response.");
        }

        var problem = new Microsoft.AspNetCore.Mvc.ProblemDetails
        {
            Type = type,
            Title = title,
            Status = statusCode,
            Detail = detail,
        };
        problem.Extensions["traceId"] = context.TraceIdentifier;

        return Results.Problem(
            type: problem.Type,
            title: problem.Title,
            statusCode: problem.Status,
            detail: problem.Detail,
            extensions: problem.Extensions);
    }
}
