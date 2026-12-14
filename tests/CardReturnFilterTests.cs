using Aiursoft.Kanban.Controllers;

namespace Aiursoft.Kanban.Tests;

[TestClass]
public class CardReturnFilterTests
{
    [TestMethod]
    public void NormalizeReturnAssignees_HandlesEmptyAndWhitespace()
    {
        Assert.IsNull(CardsController.NormalizeReturnAssignees(null));
        Assert.IsNull(CardsController.NormalizeReturnAssignees(string.Empty));
        Assert.IsNull(CardsController.NormalizeReturnAssignees(" ,  , "));
    }

    [TestMethod]
    public void NormalizeReturnAssignees_TrimsDeduplicatesAndDropsUnsafeTokens()
    {
        var result = CardsController.NormalizeReturnAssignees(
            " user-1 , user-2,user-1,bad token,bad\nline," + new string('a', 129));

        Assert.AreEqual("user-1,user-2", result);
    }
}
