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

    [TestMethod]
    public void NormalizeReturnStatuses_HandlesEmptyAndWhitespace()
    {
        Assert.IsNull(CardsController.NormalizeReturnStatuses(null));
        Assert.IsNull(CardsController.NormalizeReturnStatuses(string.Empty));
        Assert.IsNull(CardsController.NormalizeReturnStatuses(" ,  , "));
    }

    [TestMethod]
    public void NormalizeReturnStatuses_CanonicalizesDeduplicatesAndDropsInvalidValues()
    {
        var result = CardsController.NormalizeReturnStatuses(
            " notstarted , InProgress,NOTSTARTED,invalid,0,2,99,completed ");

        Assert.AreEqual("NotStarted,InProgress,Completed", result);
    }

    [TestMethod]
    public void NormalizeReturnCategories_HandlesEmptyAndWhitespace()
    {
        Assert.IsNull(CardsController.NormalizeReturnCategories(null));
        Assert.IsNull(CardsController.NormalizeReturnCategories(string.Empty));
        Assert.IsNull(CardsController.NormalizeReturnCategories(" ,  , "));
    }

    [TestMethod]
    public void NormalizeReturnCategories_ParsesPositiveIdsDeduplicatesAndDropsInvalidValues()
    {
        var result = CardsController.NormalizeReturnCategories(
            " 12 , 5,12,0,-3,abc,+7, 25 ");

        Assert.AreEqual("12,5,25", result);
    }
}
