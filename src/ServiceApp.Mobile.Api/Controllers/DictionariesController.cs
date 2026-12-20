using Microsoft.AspNetCore.Mvc;
using RoyalApps.Repositories;

namespace RoyalApps.Areas.API;

public class DictionariesController : ApiControllerBase
{
    private readonly IDictionariesRepository _dictionariesRepository;

    public DictionariesController(IDictionariesRepository dictionariesRepository)
    {
        _dictionariesRepository = dictionariesRepository;
    }

    [HttpGet]
    public IActionResult GetCountries()
    {
        var result = _dictionariesRepository.GetCountries();
        return Ok(result);
    }

    [HttpGet]
    public IActionResult GetAllTypesServices()
    {
        var result = _dictionariesRepository.GetAllTypesServices(Culture);
        return Ok(result);
    }

    [HttpGet]
    public IActionResult GetFailureSubjects()
    {
        var result = _dictionariesRepository.GetFailureSubjects(Culture);
        return Ok(result);
    }

    [HttpGet]
    public IActionResult GetDistanceArea()
    {
        var result = _dictionariesRepository.GetDistanceArea();
        return Ok(result);
    }

    [HttpGet]
    public IActionResult GetAccountType()
    {
        var result = _dictionariesRepository.GetAccountTypes();
        return Ok(result);
    }

    [HttpGet]
    public IActionResult CreditCardType()
    {
        var result = _dictionariesRepository.GetCreditCardTypes();
        return Ok(result);
    }
}
