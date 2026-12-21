using Microsoft.Extensions.Configuration;
using OpenQA.Selenium;
using OpenQA.Selenium.Chrome;
using OpenQA.Selenium.Support.UI;

namespace XYN_Trader.Web;

public sealed record SignalArticle(string Url, string Text);

public static class Selenium
{
    public static IReadOnlyList<SignalArticle> GetArticleText(IConfiguration configuration)
    {
        string loginUrl = configuration["GoldDan:Login"] ?? throw new InvalidOperationException("Липсва GoldDan:Login.");
        string signalUrl = configuration["GoldDan:Signals"] ??  throw new InvalidOperationException("Липсва GoldDan:Signals.");
        string username = configuration["GoldDan:Username"] ?? throw new InvalidOperationException("Липсва GoldDan:Username.");
        string password = configuration["GoldDan:Password"] ?? throw new InvalidOperationException("Липсва GoldDan:Password.");

        var options = new ChromeOptions();
        options.AddArgument("--headless=new");
        options.AddArgument("--window-size=1920,1080");
        using IWebDriver driver = new ChromeDriver(options);
        var wait = new WebDriverWait(driver, TimeSpan.FromSeconds(20));
        var page = new SignalPage(driver);

        driver.Navigate().GoToUrl(loginUrl);
        Thread.Sleep(1000); 
        page.Login(username, password);

        driver.Navigate().GoToUrl(signalUrl);
        return page.GetArticlesText()
            .Select(text => new SignalArticle(signalUrl, text))
            .ToList();
    }
}
