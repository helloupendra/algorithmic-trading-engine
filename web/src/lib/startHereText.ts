/**
 * Every word "Start here" shows (pages/funds/StartHerePage.tsx), in plain
 * English and in Hinglish (Hindi in the Roman alphabet). One object per
 * language with the same keys: the type below makes a missing key a compile
 * error, and startHereText.test.ts checks it again at run time.
 *
 * Written for someone new to money: short sentences, a term explained in
 * brackets the first time, every number said in words. Education only: the
 * strongest wording is "fits you"; mutualFunds.test.ts scans this file for
 * ranking and advice words.
 */

import type { StartTypeId } from './startHere'

export type Lang = 'en' | 'hi'

interface TypeText {
  /** "Nifty 50 index fund". */
  name: string
  /** Two or three one-line reasons the type fits the answers. */
  why: string[]
  /** One line on what can go wrong. */
  wrong: string
}

const en = {
  title: 'Start here',
  intro: 'Five short questions. At the end you get a plan: how much to put in each month, and which kind of mutual fund fits each part.',
  language: 'Language',
  english: 'English',
  hinglish: 'Hinglish',
  questionOf: (n: number, of: number) => `Question ${n} of ${of}`,
  back: 'Back',
  next: 'Next',
  startAgain: 'Start again',
  print: 'Print or save as PDF',
  rupeesPerMonth: '₹ a month',
  typeAmount: 'Type an amount in rupees, like 50,000.',

  q1: 'How much money comes into your bank each month?',
  whyAsk: 'Why we ask:',
  q1Help: 'Your take-home pay or income, after tax. A rough number is fine.',
  q1Why: 'So we know how much is left each month.',
  q1Example: 'e.g. 50,000',
  q2: 'How much do you spend each month? Rent, food, EMIs, bills, everything.',
  q2Help: 'Add up everything that goes out in a normal month.',
  q2Why: 'So we know how much is left each month.',
  q2Example: 'e.g. 30,000',
  typeToGoOn: 'Type an amount to go on.',
  savesAbout: (x: string) => `So you save about ${x} a month.`,

  stopTitle: 'Right now nothing is left over to invest.',
  tinyTitle: (x: string) => `About ${x} is left each month. That is too little to split into a plan yet.`,
  stopLead: 'That is common, and it can change. First:',
  stopSteps: [
    'Write down every rupee you spend for one month.',
    'Cut one or two costs you can live without.',
    'Pay off costly loans first, like a credit card balance.',
    'Keep a little money aside in your bank for emergencies.',
  ],
  stopAgain: 'When money is left over each month, come back and start again.',

  q3: 'Do you have money kept aside for emergencies, like a job loss or a hospital bill?',
  q3Why: 'Emergency money comes first. Without it, a job loss or a hospital bill forces you to take money out of your funds at a bad time.',
  q3None: 'None',
  q3Some: 'Some, less than 6 months of spending',
  q3Enough: '6 months of spending or more',

  q4: 'What is this money for, and when will you need it?',
  q4Why: 'The time decides the fund type: money needed soon must not be in shares.',
  q4NotReady:
    "Since you don't have 6 months of spending kept aside, half of what you can invest first builds your emergency money in a liquid fund. The next questions are for the other half.",
  q4Ready: 'Your emergency money is ready, so everything you can invest goes to your goal.',
  q4Within1: 'Within 1 year',
  q4Within1Example: 'A phone, a trip',
  q4OneToThree: '1 to 3 years',
  q4OneToThreeExample: 'A bike, a wedding',
  q4ThreeToFive: '3 to 5 years',
  q4ThreeToFiveExample: 'A down payment on a house',
  q4FivePlus: '5 years or more',
  q4FivePlusExample: "Retirement, a child's education",

  q5: 'Say you put in ₹1,00,000 and for a few months it shows ₹70,000. What would you do?',
  q5Why: 'This shows how much up-and-down you can live with; it decides the type for long-term money.',
  q5Out: 'Take my money out',
  q5Wait: 'Wait for it to come back',
  q5More: 'Put in more',

  planTitle: 'Your plan',
  planLead: (income: string, spending: string, saved: string) => `${income} comes in each month and ${spending} goes out, so about ${saved} is left.`,
  ruleTitle: 'How the amounts are worked out',
  ruleLines: [
    '20 out of every 100 rupees left over stay in your bank, for surprises in spending.',
    'The other 80 go into mutual funds.',
    'Emergency money comes first: 6 months of spending, kept in a liquid fund. Until it is there, half of the 80 goes to it.',
    'All amounts are rounded to the nearest ₹100.',
  ],
  lineEmergency: (amount: string, target: string, months: string) =>
    `${amount} every month → Liquid fund (your emergency money), until it reaches ${target}, about ${months}.`,
  lineEmergencyHeld: (held: string, total: string) =>
    `The money you already keep aside is counted as about 3 months of spending (${held}). With it, that makes ${total}, 6 months of your spending.`,
  lineGoal: (amount: string, type: string) => `${amount} every month → ${type}.`,
  lineBoth: (amount: string) =>
    `${amount} every month → Liquid fund. It keeps your emergency money and the money you need within a year in one place.`,
  lineWithinYear: (amount: string) => `${amount} every month → Liquid fund (the money you need within a year).`,
  lineAfter: (amount: string, type: string) => `After that, put the full ${amount} in the ${type}.`,
  lineBank: (amount: string) => `${amount} every month stays in your bank, for surprises in spending.`,
  months: (n: number) => (n === 1 ? '1 month' : `${n} months`),

  forType: (type: string) => `About the ${type}`,
  whyTitle: 'Why this type',
  wrongTitle: 'What can go wrong',
  lowestPoint: (lakh: string, low: string, since: string) =>
    `In the past: ${lakh} in the middle fund of this type once showed as ${low} at its lowest point (since ${since}).`,
  didTitle: 'How this type did',
  pastNote: 'Past, not promised.',
  middleFund: 'The middle fund: half the funds of this type did better than this, half did worse.',
  grewLine: (g5: string, g10: string) =>
    `Average yearly growth of the middle fund: ${g5} a year over the last 5 years, ${g10} over the last 10 years.`,
  fellLine: (fall: string, since: string, funds: number, openBefore: string) =>
    `Its biggest fall from a high since ${since}: ${fall}. That is the middle of ${funds} funds of this type open since before ${openBefore}.`,
  notKnown: 'not known yet',
  noFigures: 'The past figures for this type are not worked out yet.',

  fundsTitle: 'Funds of this type',
  fundsRule: 'Listed by a fixed rule: Direct plan, Growth, at least 5 years old, lowest yearly cost first.',
  fundsNotPicks: 'The same rule lists every type. It is not a choice made for you: any fund here is the same kind of fund.',
  fundsCount: (shown: number, matching: number, all: number) =>
    `${shown} of the ${matching} funds that meet the rule (${all} funds of this type in all).`,
  colFund: 'Fund',
  colCost: 'Yearly cost',
  colGrowth: 'Average yearly growth, last 5 years',
  colAge: 'Age',
  lowestCost: 'Lowest cost',
  years: (n: number) => (n === 1 ? '1 year' : `${n} years`),
  noFunds: 'No fund of this type meets the rule yet.',
  termsTitle: 'Words used here',
  terms: [
    'Yearly cost (TER, total expense ratio): the part of your money the fund keeps each year to run itself. 0.20% is ₹20 a year on every ₹10,000.',
    'Direct plan: bought straight from the fund house, with no agent commission, so its yearly cost is lower than the "Regular" plan of the same fund.',
    'Growth: the fund keeps all its gains invested instead of paying them out to you.',
    'Average yearly growth (CAGR): the steady yearly rate that would turn the starting money into the end money.',
    'SIP (systematic investment plan): a fixed amount that goes from your bank into the fund on its own each month.',
  ],

  growTitle: 'What this could grow to',
  growLine: (type: string, years: string, value: string) =>
    `The money that goes into the ${type} could be about ${value} after ${years} (not promised).`,
  growPaid: (amount: string, months: string) => `${amount} a month for ${months}`,
  growThen: 'then',
  growHow: (paid: string, invested: string, rate: string, over: string, value: string) =>
    `How it is worked out: ${paid} puts in ${invested}. Each payment grows from the month it goes in, at ${rate} a year (the middle fund of this type over the last ${over}). Added up, that is about ${value}. Real growth goes up and down from year to year.`,
  growNoRate: 'The past growth of this type is not worked out yet, so no amount is shown.',

  startTitle: 'How to start',
  start1: "Open any SEBI-registered investing app, or the fund house's own website.",
  start2: 'Search the fund name, then choose "Direct" and "Growth".',
  start3: (sips: string) => `Start a monthly SIP of ${sips} on a date just after your salary arrives.`,
  and: 'and',
  inType: (amount: string, type: string) => `${amount} in a ${type}`,

  education: 'Education from AMFI/SEBI investor guidance and past data. Not personal advice.',
  sources: "Sources: AMFI investor education (mutualfundssahihai.com) and SEBI's categorisation of mutual fund schemes (6 Oct 2017).",
  loading: 'Loading the past figures…',

  types: {
    liquid: {
      name: 'Liquid fund',
      why: [
        'It lends money for up to 91 days to the government, banks and big companies, so its value hardly moves.',
        'You can usually get your money back the next working day.',
        'It fits money you need soon, and emergency money that must stay safe.',
      ],
      wrong: 'It grows slowly, close to a bank fixed deposit. It is not built to grow money over many years.',
    },
    'short-duration': {
      name: 'Short duration debt fund',
      why: [
        'It lends money for 1 to 3 years to the government, banks and companies.',
        'It usually grows a little more than a liquid fund, with small ups and downs.',
        'It owns no shares, so money you need in 1 to 3 years is not exposed to a share market fall.',
      ],
      wrong: 'When interest rates go up, its value can dip for some weeks or months.',
    },
    'conservative-hybrid': {
      name: 'Conservative hybrid fund',
      why: [
        'Most of the money (75 to 90 of every 100 rupees) is lent out as bonds; the rest is in shares.',
        'The shares add some growth; the bonds keep the falls smaller.',
        'It fits a 3 to 5 year goal when a big fall would make you want your money out.',
      ],
      wrong: 'The share part can pull it down for some months in a bad year.',
    },
    'balanced-advantage': {
      name: 'Balanced advantage fund',
      why: [
        'It moves money between shares and bonds: fewer shares when they are costly, more when they are cheap.',
        'It usually falls less than a fund that owns only shares.',
        'It fits money you can leave alone for 3 years or more.',
      ],
      wrong: 'In a bad year for shares it can still fall a lot, and stay down for many months.',
    },
    'index-nifty-50': {
      name: 'Nifty 50 index fund',
      why: [
        "It owns India's 50 biggest companies, in the same mix as the Nifty 50 index.",
        'No fund manager picks shares, so its yearly cost is among the lowest of all funds.',
        'Money you need after 5 years or more has time to recover from falls.',
      ],
      wrong: 'In a bad year it can fall 30 to 40%. Money taken out during a fall turns that fall into a real loss.',
    },
  } satisfies Record<StartTypeId, TypeText>,
}

export type StartText = typeof en

const MONTHS = ['January', 'February', 'March', 'April', 'May', 'June', 'July', 'August', 'September', 'October', 'November', 'December']

/** "2019-07-01" → "July 2019"; the text as it came when it is not a date. */
export function monthYear(isoDate: string): string {
  const m = /^(\d{4})-(\d{2})/.exec(isoDate)
  const month = m ? MONTHS[Number(m[2]) - 1] : undefined
  return m && month ? `${month} ${m[1]}` : isoDate
}

const hi: StartText = {
  title: 'Start here',
  intro:
    'Paanch chhote sawaal. Aakhir mein aapko ek plan milega: har mahine kitna daalna hai, aur kaun sa mutual fund kis hisse ke liye theek baithta hai.',
  language: 'Bhasha',
  english: 'English',
  hinglish: 'Hinglish',
  questionOf: (n: number, of: number) => `Sawaal ${n} / ${of}`,
  back: 'Peeche',
  next: 'Aage',
  startAgain: 'Phir se shuru karein',
  print: 'Print karein ya PDF save karein',
  rupeesPerMonth: '₹ har mahine',
  typeAmount: 'Rupaye mein amount likhiye, jaise 50,000.',

  q1: 'Har mahine aapke bank mein kitna paisa aata hai?',
  whyAsk: 'Kyun pooch rahe hain:',
  q1Help: 'Tax ke baad haath mein aane wali salary ya kamaai. Andaaza bhi chalega.',
  q1Why: 'Taaki pata chale ki har mahine kitna bachta hai.',
  q1Example: 'jaise 50,000',
  q2: 'Har mahine aap kitna kharch karte hain? Kiraya, khaana, EMI, bills, sab kuch.',
  q2Help: 'Ek normal mahine mein jo bhi paisa jaata hai, sab jodiye.',
  q2Why: 'Taaki pata chale ki har mahine kitna bachta hai.',
  q2Example: 'jaise 30,000',
  typeToGoOn: 'Aage badhne ke liye amount likhiye.',
  savesAbout: (x: string) => `Matlab aap har mahine lagbhag ${x} bachaate hain.`,

  stopTitle: 'Abhi invest karne ke liye kuch nahi bachta.',
  tinyTitle: (x: string) => `Har mahine lagbhag ${x} bachta hai. Abhi plan mein baantne ke liye yeh bahut kam hai.`,
  stopLead: 'Aisa aksar hota hai, aur yeh badal sakta hai. Pehle:',
  stopSteps: [
    'Ek mahine tak har kharch ka hisaab likhiye.',
    'Ek-do kharche kam kijiye jinke bina kaam chal sakta hai.',
    'Mehenge loan pehle chukaaiye, jaise credit card ka baaki paisa.',
    'Emergency ke liye bank mein thoda paisa alag rakhiye.',
  ],
  stopAgain: 'Jab har mahine kuch paisa bachne lage, tab wapas aakar phir se shuru kijiye.',

  q3: 'Kya aapke paas emergency ke liye paisa alag rakha hai, jaise naukri chhootne ya hospital ke bill ke liye?',
  q3Why: 'Emergency ka paisa sabse pehle. Iske bina naukri jaane ya hospital ke bill par aapko galat samay par funds se paisa nikaalna padta hai.',
  q3None: 'Bilkul nahi',
  q3Some: 'Thoda, 6 mahine ke kharch se kam',
  q3Enough: '6 mahine ke kharch jitna ya usse zyada',

  q4: 'Yeh paisa kis kaam ke liye hai, aur kab chahiye?',
  q4Why: 'Samay se fund ka type tay hota hai: jaldi chahiye wala paisa shares mein nahi hona chahiye.',
  q4NotReady:
    'Aapke paas 6 mahine ka kharcha alag nahi hai, isliye lagane layak paise ka aadha hissa pehle Liquid fund mein emergency paisa banayega. Agle sawaal baaki aadhe ke liye hain.',
  q4Ready: 'Aapka emergency paisa ready hai, isliye poora paisa aapke goal mein jayega.',
  q4Within1: '1 saal ke andar',
  q4Within1Example: 'Phone, trip',
  q4OneToThree: '1 se 3 saal',
  q4OneToThreeExample: 'Bike, shaadi',
  q4ThreeToFive: '3 se 5 saal',
  q4ThreeToFiveExample: 'Ghar ka down payment',
  q4FivePlus: '5 saal ya usse zyada',
  q4FivePlusExample: 'Retirement, bachche ki padhaai',

  q5: 'Maan lijiye aapne ₹1,00,000 daale aur kuch mahine tak woh ₹70,000 dikhata hai. Aap kya karenge?',
  q5Why: 'Isse pata chalta hai ki aap kitna upar-neeche seh sakte hain; lambe samay ke paise ka type isi se tay hota hai.',
  q5Out: 'Paisa nikaal lena',
  q5Wait: 'Wapas aane ka intezaar karna',
  q5More: 'Aur paisa daalna',

  planTitle: 'Aapka plan',
  planLead: (income: string, spending: string, saved: string) =>
    `Har mahine ${income} aata hai aur ${spending} kharch hota hai, to lagbhag ${saved} bachta hai.`,
  ruleTitle: 'Amount kaise nikaala gaya',
  ruleLines: [
    'Bache hue har 100 rupaye mein se 20 aapke bank mein rehte hain, achaanak kharch ke liye.',
    'Baaki 80 mutual funds mein jaate hain.',
    'Pehle emergency ka paisa: 6 mahine ka kharch, ek liquid fund mein. Jab tak woh poora na ho, 80 ka aadha usme jaata hai.',
    'Saare amount sabse paas ke ₹100 tak round kiye gaye hain.',
  ],
  lineEmergency: (amount: string, target: string, months: string) =>
    `${amount} har mahine → Liquid fund (aapka emergency ka paisa), jab tak ${target} na ho jaaye, lagbhag ${months}.`,
  lineEmergencyHeld: (held: string, total: string) =>
    `Aapke paas pehle se rakha paisa lagbhag 3 mahine ke kharch jitna maana gaya hai (${held}). Uske saath yeh ${total} ho jaata hai, yaani 6 mahine ka kharch.`,
  lineGoal: (amount: string, type: string) => `${amount} har mahine → ${type}.`,
  lineBoth: (amount: string) =>
    `${amount} har mahine → Liquid fund. Isme emergency ka paisa aur 1 saal ke andar chahiye wala paisa, dono ek jagah rehte hain.`,
  lineWithinYear: (amount: string) => `${amount} har mahine → Liquid fund (1 saal ke andar chahiye wala paisa).`,
  lineAfter: (amount: string, type: string) => `Uske baad poore ${amount} ${type} mein daaliye.`,
  lineBank: (amount: string) => `${amount} har mahine aapke bank mein rehta hai, achaanak kharch ke liye.`,
  months: (n: number) => (n === 1 ? '1 mahina' : `${n} mahine`),

  forType: (type: string) => `${type} ke baare mein`,
  whyTitle: 'Yeh type kyun',
  wrongTitle: 'Kya galat ho sakta hai',
  lowestPoint: (lakh: string, low: string, since: string) =>
    `Pehle aisa hua hai: is type ke beech wale fund mein ${lakh} sabse neeche ${low} dikha tha (${since} se ab tak).`,
  didTitle: 'Is type ne pehle kaisa kiya',
  pastNote: 'Pichhla record hai, aage ka vaada nahi.',
  middleFund: 'Beech wala fund: is type ke aadhe funds ne isse behtar kiya, aadhon ne isse kam.',
  grewLine: (g5: string, g10: string) =>
    `Beech wale fund ki saalana average badhat: pichhle 5 saal mein ${g5} har saal, pichhle 10 saal mein ${g10}.`,
  fellLine: (fall: string, since: string, funds: number, openBefore: string) =>
    `${since} se ab tak kisi high se sabse badi giraavat: ${fall}. Yeh is type ke un ${funds} funds ka beech wala hai jo ${openBefore} se pehle khule the.`,
  notKnown: 'abhi pata nahi',
  noFigures: 'Is type ke pichhle aankde abhi nikaale nahi gaye hain.',

  fundsTitle: 'Is type ke funds',
  fundsRule: 'Ek tay niyam se list: Direct plan, Growth, kam se kam 5 saal purana, sabse kam saalana kharch pehle.',
  fundsNotPicks: 'Har type ki list isi niyam se banti hai. Yeh aapke liye chuna hua fund nahi hai: yahan ka har fund ek hi tarah ka fund hai.',
  fundsCount: (shown: number, matching: number, all: number) =>
    `Niyam par khare utarne wale ${matching} funds mein se ${shown} (is type ke kul ${all} funds).`,
  colFund: 'Fund',
  colCost: 'Saalana kharch',
  colGrowth: 'Saalana average badhat, pichhle 5 saal',
  colAge: 'Umar',
  lowestCost: 'Sabse kam kharch',
  years: (n: number) => (n === 1 ? '1 saal' : `${n} saal`),
  noFunds: 'Is type ka koi fund abhi is niyam par khara nahi utarta.',
  termsTitle: 'Yahan ke shabd',
  terms: [
    'Saalana kharch (TER, total expense ratio): fund apne kaam ke liye har saal aapke paise ka jo hissa rakhta hai. 0.20% matlab har ₹10,000 par ₹20 saal ka.',
    'Direct plan: seedha fund house se, bina agent commission ke, isliye iska saalana kharch usi fund ke "Regular" plan se kam hota hai.',
    'Growth: fund apna saara munaafa wapas invest karta hai, aapko baahar nahi deta.',
    'Saalana average badhat (CAGR): woh ek jaisi saalana dar jo shuru ke paise ko aakhri paise tak le jaaye.',
    'SIP (systematic investment plan): ek tay amount jo har mahine apne aap bank se fund mein jaata hai.',
  ],

  growTitle: 'Yeh kitna ban sakta hai',
  growLine: (type: string, years: string, value: string) =>
    `${type} mein jaane wala paisa ${years} baad lagbhag ${value} ban sakta hai (vaada nahi).`,
  growPaid: (amount: string, months: string) => `${months} tak ${amount} har mahine`,
  growThen: 'phir',
  growHow: (paid: string, invested: string, rate: string, over: string, value: string) =>
    `Kaise nikaala: ${paid}, yaani kul ${invested} daala gaya. Har kisht us mahine se ${rate} saalana dar par badhti hai (is type ke beech wale fund ki pichhle ${over} ki dar). Sab jodkar lagbhag ${value}. Asli badhat saal-dar-saal upar neeche hoti hai.`,
  growNoRate: 'Is type ki pichhli badhat abhi nikaali nahi gayi hai, isliye koi amount nahi dikhaaya gaya.',

  startTitle: 'Shuru kaise karein',
  start1: 'Koi bhi SEBI-registered investing app kholiye, ya fund house ki apni website.',
  start2: 'Fund ka naam search kijiye, phir "Direct" aur "Growth" chuniye.',
  start3: (sips: string) => `${sips} ki monthly SIP shuru kijiye, salary aane ke theek baad ki kisi taareekh par.`,
  and: 'aur',
  inType: (amount: string, type: string) => `${type} mein ${amount}`,

  education: 'AMFI/SEBI ki investor guidance aur pichhle data par aadhaarit jaankari. Personal advice nahi.',
  sources: 'Sources: AMFI investor education (mutualfundssahihai.com) aur SEBI ka mutual fund schemes ka categorisation (6 Oct 2017).',
  loading: 'Pichhle aankde aa rahe hain…',

  types: {
    liquid: {
      name: 'Liquid fund',
      why: [
        'Yeh 91 din tak ke liye sarkaar, banks aur badi companies ko paisa udhaar deta hai, isliye iski value mushkil se hilti hai.',
        'Aksar agle working day paisa wapas mil jaata hai.',
        'Jaldi chahiye wale paise aur emergency ke paise ke liye theek baithta hai, jo surakshit rehna chahiye.',
      ],
      wrong: 'Yeh dheere badhta hai, bank FD ke aas-paas. Kai saalon mein paisa badhaane ke liye nahi bana.',
    },
    'short-duration': {
      name: 'Short duration debt fund',
      why: [
        'Yeh 1 se 3 saal ke liye sarkaar, banks aur companies ko paisa udhaar deta hai.',
        'Aksar liquid fund se thoda zyada badhta hai, chhote utaar-chadhaav ke saath.',
        'Isme shares nahi hote, isliye 1 se 3 saal mein chahiye wala paisa share market ki giraavat se bacha rehta hai.',
      ],
      wrong: 'Jab interest rates badhte hain, iski value kuch hafte ya mahine neeche ja sakti hai.',
    },
    'conservative-hybrid': {
      name: 'Conservative hybrid fund',
      why: [
        'Zyaadatar paisa (har 100 rupaye mein 75 se 90) bonds mein udhaar diya jaata hai; baaki shares mein.',
        'Shares thodi badhat dete hain; bonds giraavat ko chhota rakhte hain.',
        '3 se 5 saal ke goal ke liye theek baithta hai jab badi giraavat dekhkar aap paisa nikaalna chahenge.',
      ],
      wrong: 'Bure saal mein share wala hissa ise kuch mahine neeche kheench sakta hai.',
    },
    'balanced-advantage': {
      name: 'Balanced advantage fund',
      why: [
        'Yeh paisa shares aur bonds ke beech badalta rehta hai: shares mehenge hon to kam, saste hon to zyada.',
        'Aksar sirf shares wale fund se kam girta hai.',
        '3 saal ya usse zyada ke liye chhode ja sakne wale paise ke liye theek baithta hai.',
      ],
      wrong: 'Shares ke bure saal mein yeh phir bhi kaafi gir sakta hai, aur kai mahine neeche reh sakta hai.',
    },
    'index-nifty-50': {
      name: 'Nifty 50 index fund',
      why: [
        'Yeh Bharat ki 50 sabse badi companies ka maalik hai, bilkul Nifty 50 index ke mix mein.',
        'Koi fund manager shares nahi chunta, isliye iska saalana kharch sabse kam walon mein hai.',
        '5 saal ya usse baad chahiye wale paise ke paas giraavat se ubharne ka samay hota hai.',
      ],
      wrong: 'Bure saal mein yeh 30 se 40% gir sakta hai. Giraavat ke samay nikaala gaya paisa us giraavat ko asli nuksaan bana deta hai.',
    },
  },
}

export const START_TEXT: Record<Lang, StartText> = { en, hi }
