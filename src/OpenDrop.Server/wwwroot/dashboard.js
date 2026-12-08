const navigationButtons = [...document.querySelectorAll('.navigation button[aria-controls]')];
const navigationViews = navigationButtons.map(button => document.getElementById(button.getAttribute('aria-controls')));

navigationButtons.forEach((button, selected) => {
  button.addEventListener('click', () => {
    navigationButtons.forEach((item, index) => {
      const active = selected === index;
      if (active) item.setAttribute('aria-current', 'page');
      else item.removeAttribute('aria-current');
      navigationViews[index].hidden = !active;
    });
    navigationViews[selected].querySelector('h1').focus();
  });
});

document.querySelector('#home-button').addEventListener('click', () => navigationButtons[0].click());
