

namespace TaskWorker.Models
{

    public enum FlowControl
    {
        Continue = 0,
        NextPv = 1,
        EndTask = 2,
        Failed = 3
    }
}
