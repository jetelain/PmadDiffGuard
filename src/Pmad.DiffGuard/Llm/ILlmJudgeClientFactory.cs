using Microsoft.Extensions.AI;
using Pmad.DiffGuard.Cli;

namespace Pmad.DiffGuard.Llm;

public interface ILlmJudgeClientFactory
{
    (IChatClient? Client, IDisposable? Disposable) CreateClient(DiffGuardCliOptions options);
}

