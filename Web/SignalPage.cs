using OpenQA.Selenium;
using System.Collections.ObjectModel;
using OpenQA.Selenium.Support.UI;

namespace XYN_Trader.Web
{
    public class SignalPage
    {
        private readonly IWebDriver _driver;
        private readonly IJavaScriptExecutor _js;
        private readonly WebDriverWait _wait;

        public SignalPage(IWebDriver driver)
        {
            _driver = driver;
            _js = (IJavaScriptExecutor)_driver;
            _wait = new WebDriverWait(_driver, TimeSpan.FromSeconds(3));
        }



        private By LoginButtonLocator = By.XPath("//button[contains(text(),'Вход')]");
        private IWebElement LoginButtonElement => _driver.FindElement(LoginButtonLocator);
        private By ProfileButtonLocator = By.XPath("//span[contains(text(),'Профил')]");
        private By UsernameInputLocator = By.Id("_r_0_-login");
        private IWebElement UsernameInput => _driver.FindElement(UsernameInputLocator);
        private By PasswordInputLocator = By.Id("_r_1_");
        private IWebElement PasswordInput => _driver.FindElement(PasswordInputLocator);
        public By ArticleLocator => By.XPath("//div[@class='gd-prov-main']//article");
        private IWebElement Article => _driver.FindElement(ArticleLocator);


        public void Login(string username, string password)
        {
            _wait.Until(d => d.FindElement(LoginButtonLocator).Enabled);
            LoginButtonElement.Click();
            _wait.Until(d => d.FindElement(UsernameInputLocator).Enabled);
            UsernameInput.SendKeys(username);
            Thread.Sleep(500); // Optional: Wait for a short duration before entering the password
            PasswordInput.SendKeys(password);
            _wait.Until(d => d.FindElement(LoginButtonLocator).Enabled);
            LoginButtonElement.Click();
            Thread.Sleep(1000); // Optional: Wait for a short duration before proceeding
            _wait.Until(d => d.FindElement(ProfileButtonLocator).Enabled);
        }

        public IReadOnlyList<string> GetArticlesText()
        {
            var wait = new WebDriverWait(_driver, TimeSpan.FromSeconds(20));
            wait.IgnoreExceptionTypes(typeof(StaleElementReferenceException));
            return wait.Until(driver =>
            {
                var texts = driver.FindElements(ArticleLocator)
                    .Select(article => article.Text.Trim())
                    .Where(text => !string.IsNullOrWhiteSpace(text))
                    .ToList();
                return texts.Count > 0 ? texts : null;
            })!;
        }

        // Extract all text
        public string GetArticleText()
        {
            return Article.GetAttribute("textContent") ?? string.Empty;
        }

        // Extract HTML
        public string GetArticleHtml()
        {
            return Article.GetAttribute("innerHTML") ?? string.Empty;
        }

        // Extract outer HTML
        public string GetArticleOuterHtml()
        {
            return Article.GetAttribute("outerHTML") ?? string.Empty;
        }

        // Extract text lines
        public List<string> GetArticleLines()
        {
            return GetArticleText()
                .Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(x => x.Trim())
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .ToList();
        }

        // Extract all individual text nodes recursively
        public List<string> GetAllTextNodes()
        {
            var result = (ReadOnlyCollection<object>)_js.ExecuteScript(@"
                const article = arguments[0];

                const walker = document.createTreeWalker(
                    article,
                    NodeFilter.SHOW_TEXT
                );

                const texts = [];

                while (walker.nextNode()) {
                    const text = walker.currentNode.textContent.trim();

                    if (text.length > 0) {
                        texts.push(text);
                    }
                }

                return texts;
            ", Article);

            return result.Select(x => x.ToString()!).ToList();
        }
    }
}
