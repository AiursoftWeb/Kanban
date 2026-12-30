using System.CommandLine;
using Aiursoft.AiurProtocol.Models;
using Aiursoft.CommandFramework.Framework;
using Aiursoft.Kanban.SDK;
using Aiursoft.Kanban.SDK.Models;

namespace Aiursoft.Kanban.Client;

public sealed class CategoryHandler : NavigationCommandHandlerBuilder
{
    protected override string Name => "category";
    protected override string Description => "List, create, rename, move or delete board categories.";
    protected override CommandHandlerBuilder[] GetSubCommandHandlers() =>
        [new ListHandler(), new CreateHandler(), new RenameHandler(), new MoveHandler(), new DeleteHandler()];

    private sealed class ListHandler : KanbanCommandHandler
    {
        protected override string Name => "list";
        protected override string Description => "List categories in a board.";
        private readonly Option<int> _boardId = new("--board-id") { Description = "Board ID.", Required = true };
        protected override IEnumerable<Option> CommandOptions() => [_boardId];
        protected override async Task<AiurResponse> InvokeAsync(KanbanApiClient client, ParseResult context) =>
            await client.GetBoardAsync(context.GetValue(_boardId));

        protected override void WriteText(TextWriter output, AiurResponse response)
        {
            if (response is not BoardResponse board)
            {
                base.WriteText(output, response);
                return;
            }

            output.WriteLine($"Board: {board.Board.Id}  {board.Board.Name}");
            foreach (var category in board.Board.Categories.OrderBy(c => c.Order))
            {
                output.WriteLine(
                    $"  {category.Id}  {category.Name}  Order: {category.Order}{(category.IsDefault ? "  (Default)" : string.Empty)}");
            }
        }
    }

    private sealed class CreateHandler : KanbanCommandHandler
    {
        protected override string Name => "create";
        protected override string Description => "Create a category in a board.";
        private readonly Option<int> _boardId = new("--board-id") { Required = true };
        private readonly Option<string> _name = new("--name") { Required = true };
        protected override IEnumerable<Option> CommandOptions() => [_boardId, _name];
        protected override async Task<AiurResponse> InvokeAsync(KanbanApiClient client, ParseResult context) =>
            await client.CreateCategoryAsync(context.GetValue(_boardId), new CreateCategoryRequest
            {
                Name = context.GetValue(_name)!
            });
    }

    private sealed class RenameHandler : KanbanCommandHandler
    {
        protected override string Name => "rename";
        protected override string Description => "Rename a category.";
        private readonly Option<int> _id = new("--id") { Required = true };
        private readonly Option<string> _name = new("--name") { Required = true };
        protected override IEnumerable<Option> CommandOptions() => [_id, _name];
        protected override async Task<AiurResponse> InvokeAsync(KanbanApiClient client, ParseResult context) =>
            await client.UpdateCategoryAsync(context.GetValue(_id), new UpdateCategoryRequest
            {
                Name = context.GetValue(_name)!
            });
    }

    private sealed class MoveHandler : KanbanCommandHandler
    {
        protected override string Name => "move";
        protected override string Description => "Move a category to a zero-based position within its board.";
        private readonly Option<int> _id = new("--id") { Required = true };
        private readonly Option<int> _order = new("--order") { Required = true };
        protected override IEnumerable<Option> CommandOptions() => [_id, _order];
        protected override async Task<AiurResponse> InvokeAsync(KanbanApiClient client, ParseResult context) =>
            await client.MoveCategoryAsync(context.GetValue(_id), context.GetValue(_order));
    }

    private sealed class DeleteHandler : KanbanCommandHandler
    {
        protected override string Name => "delete";
        protected override string Description => "Delete an empty non-default category.";
        private readonly Option<int> _id = new("--id") { Required = true };
        protected override IEnumerable<Option> CommandOptions() => [_id];
        protected override async Task<AiurResponse> InvokeAsync(KanbanApiClient client, ParseResult context) =>
            await client.DeleteCategoryAsync(context.GetValue(_id));
    }
}
