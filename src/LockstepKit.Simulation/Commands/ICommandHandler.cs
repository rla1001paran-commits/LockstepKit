namespace LockstepKit.Simulation.Commands
{
    public interface ICommandHandler
    {
        CommandType TargetType { get; }
        void Execute(GameCommand command, int tick);
    }

    public abstract class CommandHandlerBase<T> : ICommandHandler where T : GameCommand
    {
        public abstract CommandType TargetType { get; }

        public void Execute(GameCommand command, int tick)
        {
            if (command is T typed)
                ExecuteTyped(typed, tick);
        }

        protected abstract void ExecuteTyped(T command, int tick);
    }
}
